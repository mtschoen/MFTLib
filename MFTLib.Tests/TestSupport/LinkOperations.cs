using static MFTLib.Tests.TestSupport.LinkJournal;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A volume of linked files in memory that performs random operations and says what NTFS writes for each: the
///     records, and for each record the events an index in step must raise. It is the truth the journal rules are
///     checked against, and knows nothing of rows.
/// </summary>
sealed class LinkOperations(Random random, int files, int maximumLinks)
{
    /// <summary>
    ///     One record with its events. <paramref name="RepeatedEvents" /> are what the record raises when the process
    ///     restarted since the cycle's first record, which only a running process remembers.
    /// </summary>
    internal readonly record struct Step(UsnJournalEntry Record, string[] Events, string[] RepeatedEvents);

    sealed class LinkedFile
    {
        public ushort Sequence;
        public List<JournalLink> Names { get; } = [];
        public List<(JournalLink Was, JournalLink Held)> Pending { get; } = [];
        public bool SizeKnown = true;
        public bool LastWriteKnown = true;
        public bool Exists => Names.Count + Pending.Count != 0;
    }

    static readonly uint[] Folders = [FolderA, FolderB, FolderC];
    readonly LinkedFile[] _files = [.. Enumerable.Range(0, files).Select(_ => new LinkedFile())];
    /// <summary>The path each name in <c>$Deleted</c> had, by its name there, until the index finishes it.</summary>
    readonly Dictionary<string, (ulong Record, string Path)> _waiting = [];
    int _heldNames;

    internal int FileCount => files;

    /// <summary>Gives every file its first names and writes them to the block, as a scan does.</summary>
    internal void Seed(LinkJournal journal)
    {
        for (var index = 0; index < files; index++)
        {
            var file = _files[index];
            file.Sequence = 1;
            var links = 1 + random.Next(maximumLinks);
            for (var link = 0; link < links; link++)
            {
                file.Names.Add(FreeName(file));
            }

            journal.Seed(ReferenceOf(index), [.. file.Names]);
        }
    }

    /// <summary>The names file <paramref name="index" /> must show, as <see cref="LinkJournal.NamesOf" /> spells them.</summary>
    internal string[] ExpectedNames(int index) =>
    [
        .. _files[index].Names.Select(Spell).Concat(_files[index].Pending.Select(name => $"[{_waiting[name.Held.Name].Path}]"))
            .Order(StringComparer.Ordinal)
    ];

    internal (bool Size, bool LastWrite) ExpectedKnown(int index) => (_files[index].SizeKnown, _files[index].LastWriteKnown);

    internal (uint Rows, uint Files) ExpectedCounts => (LinkJournal.Folders + (uint)_files.Sum(file => file.Names.Count),
        (uint)_files.Count(file => file.Names.Count != 0));

    /// <summary>Performs one random operation that NTFS allows.</summary>
    internal Step[] Next()
    {
        var index = random.Next(files);
        var file = _files[index];
        if (!file.Exists)
        {
            return Create(index);
        }

        if (file.Names.Count == 0)
        {
            return FinishHeld(index);
        }

        return random.Next(12) switch
        {
            0 or 1 or 2 when file.Names.Count < maximumLinks => Add(index),
            3 or 4 when file.Names.Count > 1 => Remove(index),
            5 or 6 => Rename(index),
            7 when file.Names.Count > 1 => RenameOntoOwnLink(index),
            8 => Write(index),
            9 => HoldAndRemove(index),
            10 when file.Pending.Count != 0 => FinishHeld(index),
            11 when file.Names.Count == 1 && file.Pending.Count == 0 => DeleteLast(index),
            _ => ChangeAttributes(index)
        };
    }

    Step[] Create(int index)
    {
        var file = _files[index];
        file.Sequence++;
        file.SizeKnown = file.LastWriteKnown = false;
        file.Names.Add(FreeName(file));
        var name = file.Names[0];
        string[] events = [$"Created {Spell(name)}"];
        return
        [
            StepOf(index, name, UsnReason.FileCreate, events),
            StepOf(index, name, UsnReason.FileCreate | UsnReason.Close, [], events)
        ];
    }

    Step[] Add(int index)
    {
        var name = FreeName(_files[index]);
        _files[index].Names.Add(name);
        return [StepOf(index, name, UsnReason.HardLinkChange | UsnReason.Close, [$"Created {Spell(name)}"])];
    }

    Step[] Remove(int index)
    {
        var name = TakeName(_files[index]);
        return [StepOf(index, name, UsnReason.HardLinkChange | UsnReason.Close, [$"Deleted {Spell(name)}"])];
    }

    Step[] Rename(int index)
    {
        var file = _files[index];
        var before = TakeName(file);
        var after = random.Next(4) == 0 ? before with { Name = SwapCase(before.Name) } : FreeName(file, before);
        if (file.Names.Contains(after))
        {
            after = FreeName(file, before);
        }

        file.Names.Add(after);
        return RenameSteps(index, before, after, $"Renamed {Spell(after)} from {Spell(before)}");
    }

    Step[] RenameOntoOwnLink(int index)
    {
        var before = TakeName(_files[index]);
        var target = _files[index].Names[random.Next(_files[index].Names.Count)];
        return RenameSteps(index, before, target, $"Deleted {Spell(before)}");
    }

    Step[] RenameSteps(int index, JournalLink before, JournalLink after, string change) =>
    [
        StepOf(index, before, UsnReason.RenameOldName, []),
        StepOf(index, after, UsnReason.RenameNewName, [change]),
        StepOf(index, after, UsnReason.RenameNewName | UsnReason.Close, [])
    ];

    Step[] Write(int index)
    {
        var file = _files[index];
        file.SizeKnown = file.LastWriteKnown = false;
        var through = file.Names[random.Next(file.Names.Count)];
        string[] events = [.. file.Names.Select(name => $"Modified {Spell(name)}")];
        return
        [
            StepOf(index, through, UsnReason.DataExtend, events),
            StepOf(index, through, UsnReason.DataExtend | UsnReason.Close, [], events)
        ];
    }

    Step[] ChangeAttributes(int index)
    {
        var file = _files[index];
        file.LastWriteKnown = false;
        return
        [
            StepOf(index, file.Names[random.Next(file.Names.Count)], UsnReason.BasicInfoChange | UsnReason.Close,
                [.. file.Names.Select(name => $"Modified {Spell(name)}")])
        ];
    }

    // The handle stays open, so the cycle does too.
    Step[] HoldAndRemove(int index)
    {
        var name = TakeName(_files[index]);
        var held = LinkJournal.Pending($"{++_heldNames:X8}");
        _files[index].Pending.Add((name, held));
        _waiting.Add(held.Name, (ReferenceOf(index).RecordNumber, Spell(name)));
        return
        [
            StepOf(index, name, UsnReason.RenameOldName, []),
            StepOf(index, held, UsnReason.RenameNewName, [$"DeletePending {Spell(name)}"])
        ];
    }

    Step[] FinishHeld(int index)
    {
        var file = _files[index];
        var (was, held) = file.Pending[random.Next(file.Pending.Count)];
        var isLast = file.Names.Count == 0 && file.Pending.Count == 1;
        file.Pending.Remove((was, held));
        return
        [
            StepOf(index, held, isLast
                ? UsnReason.FileDelete | UsnReason.Close
                : UsnReason.RenameNewName | UsnReason.HardLinkChange | UsnReason.Close, [$"Deleted {Spell(was)}"])
        ];
    }

    /// <summary>
    ///     Accepts the pending name a record finished. The record names only the entry in <c>$Deleted</c>, which no row
    ///     holds, so of several pending names of the file the index may take any; the two then trade places.
    /// </summary>
    internal bool TryFinish(UsnJournalEntry record, string change)
    {
        if (!_waiting.Remove(record.FileName, out var expected))
        {
            return false;
        }

        if (change == $"Deleted {expected.Path}")
        {
            return true;
        }

        var other = _waiting.FirstOrDefault(name => name.Value.Record == record.RecordNumber && change == $"Deleted {name.Value.Path}");
        if (other.Key is null)
        {
            return false;
        }

        _waiting[other.Key] = expected;
        return true;
    }

    Step[] DeleteLast(int index)
    {
        var name = TakeName(_files[index]);
        return [StepOf(index, name, UsnReason.FileDelete | UsnReason.Close, [$"Deleted {Spell(name)}"])];
    }

    JournalLink TakeName(LinkedFile file)
    {
        var position = random.Next(file.Names.Count);
        var name = file.Names[position];
        file.Names.RemoveAt(position);
        return name;
    }

    JournalLink FreeName(LinkedFile file, JournalLink? except = null)
    {
        while (true)
        {
            var name = new JournalLink(Folders[random.Next(Folders.Length)], $"n{random.Next(maximumLinks + 4)}");
            if (!file.Names.Contains(name) && name != except)
            {
                return name;
            }
        }
    }

    static string SwapCase(string name) => char.IsUpper(name[0]) ? name.ToLowerInvariant() : name.ToUpperInvariant();

    static string Spell(JournalLink link) =>
        $"{(link.ParentRecordNumber == FolderA ? "A" : link.ParentRecordNumber == FolderB ? "B" : "C")}/{link.Name}";

    JournalFileReference ReferenceOf(int index) => new(FirstFile + (uint)index, _files[index].Sequence);

    Step StepOf(int index, JournalLink link, UsnReason reason, string[] events, string[]? repeatedEvents = null)
    {
        var file = ReferenceOf(index);
        return new Step(JournalEntries.Create(file.RecordNumber, 0, link.Name, reason, FileAttributes.Archive,
            link.ParentRecordNumber, file.SequenceNumber, Moment), events, repeatedEvents ?? events);
    }
}
