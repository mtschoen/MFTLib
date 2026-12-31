using MFTLib.Index;

namespace MFTLib;

/// <summary>
/// Restores names before posting construction. The first tip freezes the set of files: later reads extend
/// their histories only, so concurrent writes cannot make the scan chase an ever-moving journal tip.
/// </summary>
sealed class ScanWindow(VolumeKey volume, UsnJournalCursor armed, IVolumeAccess access, IVolumeScan scan,
    ISourceOperationReporter operation, CancellationToken cancellationToken)
{
    readonly HashSet<uint> _extensionFiles = [];
    readonly HashSet<ulong> _deletedDirectories = [];
    readonly Dictionary<uint, History> _files = [];
    readonly Dictionary<FileLayoutMiss, int> _misses = [];
    int _queries;
    int _answers;
    UsnJournalCursor _cursor;

    internal JournalCheckpointLoss? Loss { get; private set; }

    sealed class History(uint number, ushort sequence)
    {
        internal uint Number { get; } = number;
        internal ushort Sequence { get; } = sequence;
        internal ulong Reference => ((ulong)Sequence << 48) | Number;
        internal List<UsnJournalEntry> Records { get; } = [];
        internal bool Affected { get; set; }
    }

    readonly record struct Replacement(uint Number, IReadOnlyList<FileLinkName> Names);

    internal void NoteExtension(uint record) => _extensionFiles.Add(record);

    internal void LogLayoutQueries(string channel)
    {
        if (!BrokerDiagnostics.Enabled)
        {
            return;
        }
        var missing = _misses.Values.Sum();
        var reasons = Enum.GetValues<FileLayoutMiss>().Select(reason => $"{reason}={_misses.GetValueOrDefault(reason)}");
        BrokerDiagnostics.Log(channel, $"Scan layouts {volume}: queries={_queries} answered={_answers} " +
            $"null={missing} failed={_queries - _answers - missing} {string.Join(' ', reasons)}");
    }

    internal long Restore(BlockWriter writer)
    {
        using var scope = writer.Block.TakeAccess();
        _cursor = armed;
        List<Replacement> replacements;
        try
        {
            ReadThrough(writer.Block, Tip(), selecting: true);
            replacements = Resolve(writer);
        }
        catch (Exception failure) when (failure is IOException or InvalidOperationException or
            UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Loss = JournalCheckpointCheck.Check(volume, armed, JournalCheckpointLossDetection.ScanCatchUp);
            if (Loss is null)
            {
                throw;
            }
            // No rows have changed. The scanned snapshot can still be served as unresumable.
            return 0;
        }
        return Write(writer, scope, replacements);
    }

    void Progress()
    {
        cancellationToken.ThrowIfCancellationRequested();
        operation.Processing("scan window");
    }

    long Tip()
    {
        Progress();
        var tip = access.QueryCursor(volume);
        cancellationToken.ThrowIfCancellationRequested();
        if (tip.JournalIdentifier != armed.JournalIdentifier || tip.NextUsn < armed.NextUsn)
        {
            throw new IOException("The scan window is outside the armed journal.");
        }
        return tip.NextUsn;
    }

    void ReadThrough(BlockFile block, long target, bool selecting)
    {
        while (_cursor.NextUsn < target)
        {
            Progress();
            var (entries, next) = access.ReadJournal(volume, _cursor, JournalBrokerHost.CatchUpBufferReadsPerCall);
            cancellationToken.ThrowIfCancellationRequested();
            if (next.JournalIdentifier != armed.JournalIdentifier || next.NextUsn <= _cursor.NextUsn)
            {
                throw new IOException("The scan-window read did not advance in the armed journal.");
            }
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A moved name can refer to a directory already gone when its record was scanned.
                if (selecting && entry.Usn < target && entry.IsDelete &&
                    (entry.FileAttributes & FileAttributes.Directory) != 0)
                {
                    _deletedDirectories.Add(entry.RecordNumber);
                }
                if (entry.RecordNumber >= block.RowCount)
                {
                    continue;
                }
                var number = (uint)entry.RecordNumber;
                if (!_files.TryGetValue(number, out var file))
                {
                    if (!selecting || entry.Usn >= target || !block.RowAt(number).IsLive ||
                        block.FileSequenceAt(number) != entry.SequenceNumber)
                    {
                        continue;
                    }
                    file = new History(number, entry.SequenceNumber);
                    _files.Add(number, file);
                }
                if (file.Sequence == entry.SequenceNumber)
                {
                    file.Records.Add(entry);
                    file.Affected |= selecting && entry.Usn < target && NeedsUndo(block, number, entry.Reason);
                }
            }
            _cursor = next;
        }
    }

    bool NeedsUndo(BlockFile block, uint number, UsnReason reason)
    {
        // A later rename can reuse an earlier old name. Replaying the first pair against those final
        // rows would mistake it for a rename onto another link and delete the wrong row.
        const UsnReason rename = UsnReason.RenameOldName | UsnReason.RenameNewName;
        return _extensionFiles.Contains(number) || (reason & UsnReason.HardLinkChange) != 0 ||
               ((reason & rename) != 0 && (block.RowAt(number).Flags & RowFlags.HasOtherLinks) != 0);
    }

    List<Replacement> Resolve(BlockWriter writer)
    {
        var replacements = new List<Replacement>();
        foreach (var file in _files.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!file.Affected)
            {
                continue;
            }
            var scanned = new List<FileLinkName> { NameOf(writer.Block, file.Number) };
            var rows = new List<uint>();
            writer.CollectLinkRows(file.Number, rows);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned.Add(NameOf(writer.Block, row));
            }
            var names = RestoreFile(writer.Block, file, scanned);
            if (!scanned.SequenceEqual(names))
            {
                replacements.Add(new Replacement(file.Number, names));
            }
        }
        return replacements;
    }

    static FileLinkName NameOf(BlockFile block, uint row) =>
        new(block.RowAt(row).ParentRow, NamePool.ReadRowName(block, row).ToString());

    IReadOnlyList<FileLinkName> RestoreFile(BlockFile block, History file, List<FileLinkName> scanned)
    {
        var retried = false;
        while (true)
        {
            Progress();
            _queries++;
            var layout = scan.QueryLinks(file.Reference, cancellationToken);
            if (layout.Miss is { } miss)
            {
                _misses[miss] = _misses.GetValueOrDefault(miss) + 1;
            }
            else
            {
                _answers++;
            }
            var answer = layout.Answer;
            cancellationToken.ThrowIfCancellationRequested();
            // NextUsn is exclusive. A gone file has no USN, so take one tip after the query for its delete.
            var end = answer is { } known ? checked(known.LastUsn + 1) : Tip();
            ReadThrough(block, end, selecting: false);
            var outcome = ScanWindowUndo.TryRestore(scanned, answer, armed.NextUsn, file.Records, out var names);
            if (outcome == ScanWindowOutcome.Restored)
            {
                return names;
            }
            if (outcome != ScanWindowOutcome.Contradictory || retried)
            {
                var detail = layout.Miss is { } reason && outcome == ScanWindowOutcome.RecordsEndTooEarly
                    ? $"{reason}, no matching journal delete"
                    : $"USN {answer?.LastUsn}";
                var returned = layout.ReturnedReference is { } actual ? $", returned 0x{actual:X16}" : "";
                throw new InvalidDataException($"Scan window for 0x{file.Reference:X16}{returned}: {outcome} ({detail}).");
            }
            retried = true;
        }
    }

    long Write(BlockWriter writer, BlockAccessScope scope, List<Replacement> replacements)
    {
        // Release all superseded links first: another restored file may need those slots.
        var rows = new List<uint>();
        foreach (var replacement in replacements)
        {
            Progress();
            rows.Clear();
            writer.CollectLinkRows(replacement.Number, rows);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.ForgetScannedName(row);
            }
            if (replacement.Names.Count == 0)
            {
                writer.ForgetScannedName(replacement.Number);
            }
        }
        long skipped = 0;
        foreach (var (number, names) in replacements)
        {
            Progress();
            var block = writer.Block;
            var row = block.RowAt(number);
            for (var index = 0; index < names.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (parent, name) = names[index];
                if (parent >= block.SlotCapacity || name.Length is 0 or > 255 ||
                    (!_deletedDirectories.Contains(parent) &&
                     block.RowAt((uint)parent) is not { IsLive: true, IsDirectory: true }))
                {
                    throw new InvalidDataException("Invalid name or parent in the scan window.");
                }
                var columns = new RowColumns((uint)parent, row.Flags, row.Attributes, row.Size, row.ModifiedTicks,
                    block.FileSequenceAt(number));
                var refusal = index == 0
                    ? writer.TryWriteRowUnderAccess(scope, number, name, columns)
                    : writer.TryAddLinkRow(number, name, columns, out _);
                if (refusal != WriteRefusal.None)
                {
                    writer.MarkCapacityExhausted();
                    skipped++;
                    if (writer.NameRegionsNeedGrowth)
                    {
                        return skipped;
                    }
                }
            }
        }
        return skipped;
    }
}
