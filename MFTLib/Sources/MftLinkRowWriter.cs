using MFTLib.Index;
using MFTLib.NativeInterop;

namespace MFTLib;

/// <summary>
///     Holds the further names of one scan until their files' rows are complete, then counts and emits them through
///     one acceptance loop. A name is kept only for a row in use under the same sequence number: an extension record
///     can outlive the file it was written for, and a freed row keeps one name.
/// </summary>
sealed class MftLinkRowWriter(BlockWriter writer, MftDumpRecordValidation? dumpValidation,
    ScanWindow? window, ISourceOperationReporter? operation, CancellationToken cancellationToken)
    : IDisposable
{
    const string StringOutsidePoolMessage = "Native MFT link string offset is outside its pool";

    readonly List<(MftParsedSlice Slice, bool FromExtension)> _held = [];
    readonly Dictionary<uint, List<FileLinkName>> _names = [];
    readonly HashSet<uint> _suppressed = [];
    readonly Dictionary<uint, List<FileLinkName>> _replacementLinks = [];
    uint _acceptedCount;
    bool _preflighted;

    /// <summary>Names the preflight rejected: empty, under an invalid parent, or without a current file row.</summary>
    internal long SkippedCount { get; private set; }

    /// <summary>Accepted names the emission sink refused.</summary>
    internal long WriteSkippedCount { get; private set; }

    /// <summary>Takes ownership of one link slice until preflight and emission have both finished.</summary>
    internal void Hold(MftParsedSlice slice, bool fromExtension)
    {
        _held.Add((slice, fromExtension));
    }

    internal uint AcceptedCount => (uint)(_acceptedCount - _suppressed.Sum(record => _names.GetValueOrDefault(record)?.Count ?? 0) +
        _replacementLinks.Values.Sum(names => names.Count));

    internal bool HasLinks(uint record) => _names.GetValueOrDefault(record)?.Count > 0;

    internal IReadOnlyList<FileLinkName> NamesOf(uint record) => _names.GetValueOrDefault(record) ?? [];

    internal void Replace(uint record, IReadOnlyList<FileLinkName> names)
    {
        _suppressed.Add(record);
        _replacementLinks[record] = names.Count < 2 ? [] : [.. names.Skip(1)];
    }

    /// <summary>Counts the links the production sink will accept without interning names or writing link rows.</summary>
    internal uint Preflight()
    {
        if (_preflighted)
        {
            throw new InvalidOperationException("The scan link preflight has already run.");
        }

        uint accepted = 0;
        foreach (var (slice, fromExtension) in _held)
        {
            operation?.Processing(MftBlockRowWriter.WriteStep);
            using var access = writer.Block.TakeAccess();
            Process(slice, fromExtension, access, (_, _, in link, name) =>
            {
                accepted++;
                if (window is not null)
                {
                    if (!_names.TryGetValue(link.RecordNumber, out var names))
                    {
                        names = [];
                        _names.Add(link.RecordNumber, names);
                    }

                    names.Add(new FileLinkName(link.ParentRecordNumber, name.ToString()));
                }

                return WriteRefusal.None;
            });
        }

        _acceptedCount = accepted;
        _preflighted = true;
        return AcceptedCount;
    }

    /// <summary>Extends the block once to the preflight plan, then emits every accepted link.</summary>
    /// <returns>True when a name region needs a larger block.</returns>
    internal bool Finalize(IMftLinkRowSink sink)
    {
        if (!_preflighted)
        {
            Preflight();
        }

        writer.Block.ExtendLinkCapacity(LinkLayout.PlanScanCapacity(AcceptedCount, writer.Block.SlotCapacity));
        return Write(sink);
    }

    /// <summary>Emits the preflighted links through the sink.</summary>
    /// <returns>True when a name region needs a larger block.</returns>
    internal bool Write(IMftLinkRowSink sink)
    {
        if (!_preflighted)
        {
            throw new InvalidOperationException("The scan link preflight must run before emission.");
        }

        foreach (var (slice, fromExtension) in _held)
        {
            operation?.Processing(MftBlockRowWriter.WriteStep);
            using var access = writer.Block.TakeAccess();
            var stop = Process(slice, fromExtension, access, (rowWriter, scope, in link, name) =>
                sink.TryAddLink(rowWriter, scope, in link, name));
            if (stop)
            {
                return true;
            }
        }

        if (_replacementLinks.Count > 0)
        {
            using var access = writer.Block.TakeAccess();
            foreach (var (record, names) in _replacementLinks)
            {
                var sequence = writer.Block.FileSequenceAt(record);
                foreach (var name in names)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var link = new MftScannedLink(record, sequence, (uint)name.ParentRecordNumber);
                    var refusal = sink.TryAddLink(writer, access, in link, name.Name);
                    if (refusal == WriteRefusal.None)
                    {
                        continue;
                    }

                    WriteSkippedCount++;
                    writer.MarkCapacityExhausted();
                    if (refusal == WriteRefusal.Links)
                    {
                        throw new InvalidOperationException("The scan link capacity did not fit its accepted links.");
                    }

                    if (writer.NameRegionsNeedGrowth)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    unsafe bool Process(MftParsedSlice slice, bool fromExtension, BlockAccessScope access, LinkAcceptor accept)
    {
        var poolUnits = (ulong)slice.StringUnits;
        fixed (byte* table = slice.Links)
        fixed (char* pool = slice.Strings)
        {
            for (var index = 0; index < slice.LinkCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var link = new MftPackedLink(table + (index * (int)MFTLibNative.NativeCompactLinkSize));
                var stringOffset = link.StringOffset;
                var stringLength = link.StringLength;
                if (stringOffset > poolUnits || stringLength > poolUnits - stringOffset)
                {
                    throw new InvalidDataException(StringOutsidePoolMessage);
                }

                if (_suppressed.Contains((uint)link.RecordNumber) || !HasRow(link.RecordNumber, link.SequenceNumber))
                {
                    continue;
                }

                if (fromExtension)
                {
                    window?.NoteExtension((uint)link.RecordNumber);
                }

                dumpValidation?.CheckParent(link.ParentRecordNumber);
                if (link.ParentRecordNumber >= writer.Block.RowCount || stringLength == 0 ||
                    writer.Block.RowAt((uint)link.ParentRecordNumber) is not { IsLive: true, IsDirectory: true })
                {
                    if (!_preflighted)
                    {
                        SkippedCount++;
                    }

                    continue;
                }

                var scanned = new MftScannedLink((uint)link.RecordNumber, link.SequenceNumber,
                    (uint)link.ParentRecordNumber);
                var name = new ReadOnlySpan<char>(pool + stringOffset, stringLength);
                var refusal = accept(writer, access, in scanned, name);
                if (refusal == WriteRefusal.None)
                {
                    continue;
                }

                WriteSkippedCount++;
                writer.MarkCapacityExhausted();
                if (refusal == WriteRefusal.Links)
                {
                    throw new InvalidOperationException("The scan link capacity did not fit its accepted links.");
                }

                if (writer.NameRegionsNeedGrowth)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Returns the arrays of the held slices.</summary>
    public void Dispose()
    {
        foreach (var (slice, _) in _held)
        {
            slice.Return();
        }

        _held.Clear();
    }

    bool HasRow(ulong recordNumber, ushort sequenceNumber)
    {
        var block = writer.Block;
        if (recordNumber >= block.RowCount)
        {
            return false;
        }

        ref var row = ref block.RowAt((uint)recordNumber);
        var flags = FileRow.DescriptorFlags(FileRow.ReadDescriptorWord(in row));
        return (flags & (RowFlags.InUse | RowFlags.Tombstone)) == RowFlags.InUse &&
               block.FileSequenceAt((uint)recordNumber) == sequenceNumber;
    }

    delegate WriteRefusal LinkAcceptor(BlockWriter writer, BlockAccessScope access, in MftScannedLink link,
        ReadOnlySpan<char> name);
}
