using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkJournal;
using static MFTLib.Tests.TestSupport.ObservedJournalSequences;

namespace MFTLib.Tests.Index;

/// <summary>Taking a file's names back to the position a scan was armed at (MFTLib issue 1823, "Scan window").</summary>
[TestClass]
public sealed class ScanWindowUndoTests
{
    const int FilesPerBlock = 8000;
    static readonly JournalLink[] Universe = [InA("x"), InB("x"), InB("y")];

    /// <summary>A file's whole history: its records, and its names before the first and after each.</summary>
    sealed record History(UsnJournalEntry[] Records, HashSet<JournalLink>[] States, int[] OntoOwnLink);

    static FileLinkName[] NamesOf(IEnumerable<JournalLink> links) => [.. links.Select(link => new FileLinkName(link.ParentRecordNumber, link.Name))];

    static UsnJournalEntry[] Number(UsnJournalEntry[] records) =>
    [
        .. records.Select((record, index) => JournalEntries.Create(record.RecordNumber, 100 + index, record.FileName,
            record.Reason, record.FileAttributes, record.ParentRecordNumber, record.SequenceNumber))
    ];

    /// <summary>
    ///     Every sequence of three operations on up to three names, armed at every record, answered at every later one:
    ///     the restored names, given to the real mutator with the records from the armed position, end as the file did.
    /// </summary>
    [TestMethod]
    public void EveryShortHistory_ReplaysFromTheRestoredNamesToItsEnd() =>
        Assert.IsGreaterThan(50_000, CheckAll(Histories(3)));

    /// <summary>Histories of twelve operations, picked by seed, for what three cannot hold.</summary>
    [TestMethod]
    public void RandomLongHistories_ReplayFromTheRestoredNamesToTheirEnd() =>
        Assert.IsGreaterThan(30_000, CheckAll(Enumerable.Range(1, 150).Select(RandomHistory)));

    static History RandomHistory(int seed)
    {
        var random = new Random(seed);
        var history = new History([], [Universe.Where(_ => random.Next(2) == 0).ToHashSet()], []);
        for (var operation = 0; operation < 12; operation++)
        {
            var choices = NextOperations(history.States[^1], operation)
                .Where(choice => (choice.Records[^1].Reason & UsnReason.FileDelete) == 0).ToArray();
            var (records, states, isOntoOwnLink) = choices[random.Next(choices.Length)];
            history = new History([.. history.Records, .. records], [.. history.States, .. states],
                isOntoOwnLink ? [.. history.OntoOwnLink, history.Records.Length + 1] : history.OntoOwnLink);
        }

        return history with { Records = Number(history.Records) };
    }

    static int CheckAll(IEnumerable<History> histories)
    {
        var journal = new LinkJournal(linkCapacity: 1, slotCapacity: 32);
        var file = FilesPerBlock;
        var cases = 0;
        try
        {
            foreach (var history in histories)
            {
                for (var armed = 0; armed <= history.Records.Length; armed++)
                {
                    foreach (var answered in AnswersFrom(history, armed))
                    {
                        if (file == FilesPerBlock)
                        {
                            journal.Dispose();
                            journal = new LinkJournal(linkCapacity: 4 * FilesPerBlock, slotCapacity: FilesPerBlock + FirstFile,
                                deltaCapacity: 16 * FilesPerBlock);
                            file = 0;
                        }

                        Check(journal, FirstFile + (uint)file++, history, armed, answered);
                        cases++;
                    }
                }
            }
        }
        finally
        {
            journal.Dispose();
        }

        return cases;
    }

    static void Check(LinkJournal journal, uint record, History history, int armed, int answered)
    {
        var atAnswer = history.States[answered];
        var scanned = atAnswer.Count != 0 ? atAnswer : history.States[armed];
        FileLinksAnswer? answer = atAnswer.Count == 0 ? null : new FileLinksAnswer(NamesOf(atAnswer), 99 + answered);
        var window = history.Records[armed..];
        var context = $"armed at {armed}, answered at {answered}: {string.Join("; ", history.Records.Select(entry => $"{entry.Reason} {entry.ParentRecordNumber}/{entry.FileName}"))}";

        var outcome = ScanWindowUndo.TryRestore(NamesOf(scanned), answer, 100 + armed, window, out var names);

        Assert.AreEqual(ScanWindowOutcome.Restored, outcome, context);
        var isMidRename = armed > 0 && history.Records[armed - 1].Reason == UsnReason.RenameOldName;
        if (scanned.Count != 0 && !isMidRename && !IsTargetOpen(history, armed, answered))
        {
            CollectionAssert.AreEquivalent(NamesOf(history.States[armed]), names.ToArray(), context);
        }

        var file = new JournalFileReference(record, 3);
        journal.Seed(file, [.. names.Select(name => new JournalLink(name.ParentRecordNumber, name.Name))]);
        journal.ApplyNumbered([.. window.Select(entry => JournalEntries.Create(record, entry.Usn, entry.FileName,
            entry.Reason, entry.FileAttributes, entry.ParentRecordNumber, file.SequenceNumber))]);

        // A scan that wrote no row has nothing to copy, and the file is found by its next data change.
        if (scanned.Count != 0)
        {
            CollectionAssert.AreEqual(history.States[^1].Select(Spell).Order(StringComparer.Ordinal).ToArray(), journal.NamesOf(record), context);
        }
    }

    /// <summary>Whether the window has a rename whose target's earlier existence its records cannot tell.</summary>
    static bool IsTargetOpen(History history, int armed, int answered)
    {
        var window = history.Records[armed..answered];
        return history.OntoOwnLink.Any(index => index >= armed && index < answered) ||
               window.Where(entry => (entry.Reason & UsnReason.RenameNewName) != 0).Any(renamed => window.Any(entry =>
                   (entry.Reason & UsnReason.HardLinkChange) != 0 && entry.FileName == renamed.FileName &&
                   entry.ParentRecordNumber == renamed.ParentRecordNumber));
    }

    static string Spell(JournalLink link) => $"{(link.ParentRecordNumber == FolderA ? "A" : "B")}/{link.Name}";

    // NTFS holds the file for the whole rename, so no answer falls between its two records.
    static IEnumerable<int> AnswersFrom(History history, int armed) =>
        Enumerable.Range(armed, history.Records.Length + 1 - armed)
            .Where(answered => answered == armed || history.Records[answered - 1].Reason != UsnReason.RenameOldName)
            .Where(answered => answered == armed
                ? armed == history.Records.Length && history.States[armed].Count != 0
                : history.States[answered].Count != 0 || (history.Records[answered - 1].Reason & UsnReason.FileDelete) != 0);

    static IEnumerable<History> Histories(int operations)
    {
        for (var mask = 0; mask < 1 << Universe.Length; mask++)
        {
            var names = Universe.Where((_, index) => (mask & (1 << index)) != 0).ToHashSet();
            foreach (var history in Extend(new History([], [names], []), operations, existed: mask != 0))
            {
                yield return history;
            }
        }
    }

    static IEnumerable<History> Extend(History history, int operations, bool existed)
    {
        yield return history with { Records = Number(history.Records) };
        if (operations == 0 || (history.States[^1].Count == 0 && existed))
        {
            yield break;
        }

        foreach (var (records, states, isOntoOwnLink) in NextOperations(history.States[^1], operations))
        {
            var next = new History([.. history.Records, .. records], [.. history.States, .. states],
                isOntoOwnLink ? [.. history.OntoOwnLink, history.Records.Length + 1] : history.OntoOwnLink);
            foreach (var longer in Extend(next, operations - 1, existed: true))
            {
                yield return longer;
            }
        }
    }

    static IEnumerable<(UsnJournalEntry[] Records, HashSet<JournalLink>[] States, bool IsOntoOwnLink)> NextOperations(
        HashSet<JournalLink> names, int operation)
    {
        if (names.Count == 0)
        {
            foreach (var name in Universe)
            {
                yield return (Create(Linked, name), [[name], [name]], false);
            }

            yield break;
        }

        foreach (var name in Universe.Where(name => !names.Contains(name)))
        {
            yield return (AddHardLink(Linked, name), [[.. names, name]], false);
        }

        foreach (var name in names)
        {
            HashSet<JournalLink> rest = [.. names.Where(other => other != name)];
            if (rest.Count == 0)
            {
                yield return (RemoveLastLink(Linked, name), [rest], false);
            }
            else
            {
                yield return (RemoveHardLink(Linked, name), [rest], false);
                var held = LinkJournal.Pending($"{operation:X8}");
                HashSet<JournalLink> waiting = [.. rest, held];
                yield return (RemoveHardLinkWhileHeld(Linked, name, held), [names, waiting, rest], false);
            }

            foreach (var target in Universe.Where(target => target != name))
            {
                HashSet<JournalLink> renamed = [.. rest, target];
                yield return (ObservedJournalSequences.Rename(Linked, name, target), [names, renamed, renamed], names.Contains(target));
            }
        }
    }

    [TestMethod]
    public void AnAddDuringTheScan_IsTakenBack_AndTheScannedOrderIsKept()
    {
        var records = Number(AddHardLink(Linked, InB("new")));
        var all = NamesOf([InB("b"), InB("new"), InA("a")]);

        var outcome = ScanWindowUndo.TryRestore(all, new FileLinksAnswer(all, 100), 100, records, out var names);

        Assert.AreEqual(ScanWindowOutcome.Restored, outcome);
        CollectionAssert.AreEqual(NamesOf([InB("b"), InA("a")]), names.ToArray());
    }

    /// <summary>The scan can have read the file at another moment than NTFS answered; the answer decides.</summary>
    [TestMethod]
    public void AScanThatSawAnotherMoment_GivesWayToTheAnswer()
    {
        var records = Number([.. RemoveHardLink(Linked, InB("b")), .. AddHardLink(Linked, InB("c"))]);

        ScanWindowUndo.TryRestore(NamesOf([InA("a")]), new FileLinksAnswer(NamesOf([InA("a"), InB("c")]), 101), 100, records, out var names);

        CollectionAssert.AreEqual(NamesOf([InA("a"), InB("b")]), names.ToArray());
    }

    [TestMethod]
    public void AFileTheScanWroteNoRowFor_StaysWithout()
    {
        var outcome = ScanWindowUndo.TryRestore([], new FileLinksAnswer(NamesOf([InA("a")]), 500), 100, [], out var names);

        Assert.AreEqual(ScanWindowOutcome.Restored, outcome);
        Assert.IsEmpty(names);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "answered past the last record")]
    [DataRow(false, DisplayName = "gone without a delete record")]
    public void AnAnswerTheRecordsDoNotReach_AsksForMoreOfTheJournal(bool exists)
    {
        FileLinksAnswer? answer = exists ? new FileLinksAnswer(NamesOf([InA("a")]), 105) : null;

        var outcome = ScanWindowUndo.TryRestore(NamesOf([InA("a")]), answer, 100, Number(AddHardLink(Linked, InB("b"))), out var names);

        Assert.AreEqual(ScanWindowOutcome.RecordsEndTooEarly, outcome);
        Assert.IsEmpty(names);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "rename target missing from the answer")]
    [DataRow(true, DisplayName = "old name still present alongside the rename target")]
    public void RecordsThatCannotLeadToTheAnswer_AreContradictory(bool hasTarget)
    {
        var records = Number(ObservedJournalSequences.Rename(Linked, InA("a"), InB("b")));
        var answer = new FileLinksAnswer(NamesOf(hasTarget ? [InA("a"), InB("b")] : [InA("a")]), 102);

        var outcome = ScanWindowUndo.TryRestore(NamesOf([InA("a")]), answer, 100, records, out var names);

        Assert.AreEqual(ScanWindowOutcome.Contradictory, outcome);
        Assert.IsEmpty(names);
    }

    [TestMethod]
    public void HistoryThatRequiresAddingALinkToANamelessFile_IsContradictory()
    {
        var first = InA("a");
        var second = InB("b");
        var records = Number([
            .. AddHardLink(Linked, first),
            .. ObservedJournalSequences.Rename(Linked, first, second),
            .. RemoveHardLink(Linked, second),
            .. AddHardLink(Linked, first)
        ]);
        var scanned = NamesOf([first]);
        var answer = new FileLinksAnswer(scanned, records[^1].Usn);

        var outcome = ScanWindowUndo.TryRestore(scanned, answer, 100, records, out var names);

        Assert.AreEqual(ScanWindowOutcome.Contradictory, outcome);
        Assert.IsEmpty(names);
    }
}
