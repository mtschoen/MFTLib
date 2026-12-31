using MFTLib.Index;
using MFTLib.NativeInterop;

namespace MFTLib;

/// <summary>
///     Hands the further names of one scan to its <see cref="IMftLinkRowSink" />, once their files' rows are complete.
///     The names a base record holds arrive with its entry, before the extension data sizes, so they are held until
///     those are applied. A name is kept only for a row in use under the same sequence number: an extension record can
///     outlive the file it was written for, and a freed row keeps one name.
/// </summary>
sealed class MftLinkRowWriter(BlockWriter writer, IMftLinkRowSink sink, MftDumpRecordValidation? dumpValidation,
    ScanWindow? window, ISourceOperationReporter? operation, CancellationToken cancellationToken)
    : IDisposable
{
    const string StringOutsidePoolMessage = "Native MFT link string offset is outside its pool";

    readonly List<MftParsedSlice> _held = [];
    bool _sizesApplied;

    /// <summary>Names skipped and counted: empty, under a parent past 32 bits, or refused by the sink.</summary>
    internal long SkippedCount { get; private set; }

    /// <summary>Takes ownership of a link slice that arrived before the sizes were applied; false after that.</summary>
    internal bool Hold(MftParsedSlice slice)
    {
        if (_sizesApplied)
        {
            return false;
        }

        _held.Add(slice);
        return true;
    }

    /// <summary>Writes the held slices, now that the sizes are applied, and holds no more.</summary>
    /// <returns>True when the name regions need a larger block.</returns>
    internal bool WriteHeld()
    {
        _sizesApplied = true;
        foreach (var slice in _held)
        {
            operation?.Processing(MftBlockRowWriter.WriteStep);
            if (Write(slice, fromExtension: false))
            {
                return true;
            }
        }

        Dispose();
        return false;
    }

    /// <summary>Hands one slice's links to the sink.</summary>
    /// <returns>True when the name regions need a larger block, so the scan stops.</returns>
    /// <exception cref="InvalidDataException">A dump check failed, or a link's name lies outside its pool.</exception>
    internal unsafe bool Write(MftParsedSlice slice, bool fromExtension)
    {
        using var access = writer.Block.TakeAccess();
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

                if (!HasRow(link.RecordNumber, link.SequenceNumber))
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
                    SkippedCount++;
                    continue;
                }

                var scanned = new MftScannedLink((uint)link.RecordNumber, link.SequenceNumber,
                    (uint)link.ParentRecordNumber);
                var name = new ReadOnlySpan<char>(pool + stringOffset, stringLength);
                if (sink.TryAddLink(writer, access, in scanned, name) == WriteRefusal.None)
                {
                    continue;
                }

                SkippedCount++;
                writer.MarkCapacityExhausted();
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
        foreach (var slice in _held)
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
}
