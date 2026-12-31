namespace MFTLib.Index;

/// <summary>One name of a file, in one directory.</summary>
readonly record struct FileLinkName(ulong ParentRecordNumber, string Name);

/// <summary>NTFS's answer about one file: every name it has that is not DOS-only, and the file's last USN, which agree with each other.</summary>
readonly record struct FileLinksAnswer(IReadOnlyCollection<FileLinkName> Names, long LastUsn);

/// <summary>How <see cref="ScanWindowUndo.TryRestore" /> ended; only <see cref="Restored" /> gives names a scan can write.</summary>
enum ScanWindowOutcome
{
    Restored,

    /// <summary>NTFS answered for a later moment than the records reach: read the journal further and ask nothing again.</summary>
    RecordsEndTooEarly,

    /// <summary>A rename record gives a name the file then lacks, or takes one it keeps. Reading more of the journal does not help.</summary>
    Contradictory
}

/// <summary>
///     Takes one file's names back to the journal position a scan was armed at. The journal says that a link changed
///     but not whether it was added or removed, which the rows decide, so replay is exact only from rows that match the
///     position it starts at. A scan reads each file some time after that position.
/// </summary>
static class ScanWindowUndo
{
    /// <summary>
    ///     Bounds the choices tried for records that contradict each other. A true history needs more than one only when
    ///     several names were each linked or unlinked and then renamed onto during one scan.
    /// </summary>
    const int MaximumAttempts = 1000;

    /// <summary>
    ///     Undoes the file's name records from the last one its answer includes to the first after
    ///     <paramref name="armedUsn" />. Applying <paramref name="records" /> to the restored names gives the file's
    ///     names at their end.
    /// </summary>
    /// <remarks>
    ///     A rename onto another link of the file leaves the same names and records as a rename to a free name, so
    ///     whether its target existed can stay open. The restored names then lack the target, unless a record would
    ///     find the file without any name, which no file is. Replay ends in the same names either way; only the event
    ///     differs, a rename for a removal.
    /// </remarks>
    /// <param name="scanned">The names the scan wrote rows for. With none there is no file data to copy, and none is restored.</param>
    /// <param name="answer">NTFS's answer, or null when the file is gone.</param>
    /// <param name="armedUsn">The journal position the scan was armed at.</param>
    /// <param name="records">The records of this file (record and sequence number) from that position on, in order.</param>
    /// <param name="names">The names at the armed position, those of <paramref name="scanned" /> first and in its order.</param>
    internal static ScanWindowOutcome TryRestore(IReadOnlyList<FileLinkName> scanned, FileLinksAnswer? answer,
        long armedUsn, IReadOnlyList<UsnJournalEntry> records, out IReadOnlyList<FileLinkName> names)
    {
        ArgumentNullException.ThrowIfNull(scanned);
        ArgumentNullException.ThrowIfNull(records);
        names = [];
        if (scanned.Count == 0)
        {
            return ScanWindowOutcome.Restored;
        }

        var last = LastRecordOf(answer, records);
        if (last < 0 && (answer is null || answer.Value.LastUsn >= armedUsn))
        {
            return ScanWindowOutcome.RecordsEndTooEarly;
        }

        var steps = NameStepsOf(records, last, out var isCreated);
        if (isCreated)
        {
            return ScanWindowOutcome.Restored;
        }

        var current = new HashSet<FileLinkName>(answer?.Names ?? [NameOf(records[last])]);
        if (!TryUndo(current, steps, out var undecided) || !TryKeepNamed(current, undecided, steps))
        {
            return ScanWindowOutcome.Contradictory;
        }

        var kept = scanned.Where(current.Remove).ToList();
        names = [.. kept, .. current];
        return ScanWindowOutcome.Restored;
    }

    enum StepKind
    {
        /// <summary>A hard-link record, which NTFS writes alike for an add and a remove.</summary>
        Toggle,
        Rename,

        /// <summary>
        ///     A new name without its old one: it repeats a rename already listed, or ends one that began before the armed
        ///     position. The file has the name, so replay changes nothing.
        /// </summary>
        Confirm
    }

    readonly record struct NameStep(StepKind Kind, FileLinkName Name, FileLinkName Previous = default);

    /// <summary>Where the undo starts: at the record with the answer's USN, or at the delete of a file that is gone; -1 when there is neither.</summary>
    static int LastRecordOf(FileLinksAnswer? answer, IReadOnlyList<UsnJournalEntry> records)
    {
        for (var index = records.Count - 1; index >= 0; index--)
        {
            var record = records[index];
            if (answer is { } known ? record.Usn == known.LastUsn : (record.Reason & UsnReason.FileDelete) != 0)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    ///     The name records up to <paramref name="last" />, in order. <paramref name="isCreated" /> says the file did not
    ///     exist at the armed position: NTFS writes the create reason alone once, and every later record of the cycle
    ///     adds to it.
    /// </summary>
    static List<NameStep> NameStepsOf(IReadOnlyList<UsnJournalEntry> records, int last, out bool isCreated)
    {
        var steps = new List<NameStep>();
        FileLinkName? previous = null;
        isCreated = false;
        for (var index = 0; index <= last; index++)
        {
            var record = records[index];
            isCreated |= record.Reason == UsnReason.FileCreate;
            if ((record.Reason & UsnReason.FileDelete) != 0)
            {
                // The last record of the file: the undo starts from the name it gives.
                break;
            }

            if ((record.Reason & UsnReason.HardLinkChange) != 0)
            {
                steps.Add(new NameStep(StepKind.Toggle, NameOf(record)));
                previous = null;
            }
            else if ((record.Reason & UsnReason.RenameOldName) != 0)
            {
                previous = NameOf(record);
            }
            else if ((record.Reason & UsnReason.RenameNewName) != 0)
            {
                steps.Add(previous is { } old
                    ? new NameStep(StepKind.Rename, NameOf(record), old)
                    : new NameStep(StepKind.Confirm, NameOf(record)));
                previous = null;
            }
        }

        return steps;
    }

    /// <summary>
    ///     Takes the names back over every step; false when they cannot be a step's result. The names left in
    ///     <paramref name="undecided" /> are rename targets of which no earlier step says whether the file had them.
    /// </summary>
    static bool TryUndo(HashSet<FileLinkName> names, List<NameStep> steps, out HashSet<FileLinkName> undecided)
    {
        undecided = [];
        for (var index = steps.Count - 1; index >= 0; index--)
        {
            var (kind, name, old) = steps[index];
            var isUndecided = undecided.Contains(name);
            switch (kind)
            {
                case StepKind.Confirm when isUndecided:
                    undecided.Remove(name);
                    names.Add(name);
                    break;
                case StepKind.Toggle when !isUndecided:
                    Toggle(names, name);
                    break;
                case StepKind.Rename:
                    if (!isUndecided && !names.Remove(name))
                    {
                        return false;
                    }

                    undecided.Add(name);
                    undecided.Remove(old);
                    if (!names.Add(old))
                    {
                        return false;
                    }

                    break;
            }
        }

        return true;
    }

    /// <summary>
    ///     Gives the file those undecided names without which a link step would find it with none, and replay would skip
    ///     that record. The file's true names are among the choices, so trying each name that could be there finds an
    ///     answer; a name no link step touches before its rename settles the step without a choice, because it then stays.
    /// </summary>
    static bool TryKeepNamed(HashSet<FileLinkName> names, HashSet<FileLinkName> undecided, List<NameStep> steps)
    {
        var attempts = MaximumAttempts;
        return TryKeepNamed(names, undecided, steps, ref attempts);
    }

    static bool TryKeepNamed(HashSet<FileLinkName> names, HashSet<FileLinkName> undecided, List<NameStep> steps,
        ref int attempts)
    {
        if (FindNamelessStep(names, steps) is not { } nameless)
        {
            return true;
        }

        if (attempts-- == 0)
        {
            return false;
        }

        var candidates = undecided.Except(names)
            .Where(name => RenameOnto(steps, name) > nameless)
            .OrderBy(name => IsToggledFirst(steps, name))
            .ToList();
        foreach (var candidate in candidates)
        {
            names.Add(candidate);
            if (TryKeepNamed(names, undecided, steps, ref attempts))
            {
                return true;
            }

            names.Remove(candidate);
            if (!IsToggledFirst(steps, candidate))
            {
                return false;
            }
        }

        return false;
    }

    static int RenameOnto(List<NameStep> steps, FileLinkName name) =>
        steps.FindIndex(step => step.Kind == StepKind.Rename && step.Name == name);

    static bool IsToggledFirst(List<NameStep> steps, FileLinkName name) =>
        steps.FindIndex(step => step.Kind == StepKind.Toggle && step.Name == name) is var toggled and >= 0 &&
        toggled < RenameOnto(steps, name);

    /// <summary>The first link step that applying the steps to <paramref name="names" /> reaches without a name, or null.</summary>
    static int? FindNamelessStep(HashSet<FileLinkName> names, List<NameStep> steps)
    {
        var current = new HashSet<FileLinkName>(names);
        for (var index = 0; index < steps.Count; index++)
        {
            var (kind, name, old) = steps[index];
            if (kind == StepKind.Rename)
            {
                current.Remove(old);
                current.Add(name);
            }
            else if (kind == StepKind.Toggle)
            {
                if (current.Count == 0)
                {
                    return index;
                }

                Toggle(current, name);
            }
        }

        return null;
    }

    static void Toggle(HashSet<FileLinkName> names, FileLinkName name)
    {
        if (!names.Remove(name))
        {
            names.Add(name);
        }
    }

    static FileLinkName NameOf(UsnJournalEntry record) => new(record.ParentRecordNumber, record.FileName);
}
