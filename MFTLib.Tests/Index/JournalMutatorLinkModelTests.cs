using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkJournal;

namespace MFTLib.Tests.Index;

/// <summary>
///     Seeded random operations on files with 1 to 40 links, applied in batches cut at random records with restarts
///     between them, against <see cref="LinkOperations" />: every row and every event must match.
/// </summary>
[TestClass]
public sealed class JournalMutatorLinkModelTests
{
    const int Files = 6;

    [TestMethod]
    public void RandomOperations_MatchTheModel_RowForRowAndEventForEvent()
    {
        for (var seed = 1; seed <= 150; seed++)
        {
            var random = new Random(seed);
            var model = new LinkOperations(random, Files, maximumLinks: seed % 3 == 0 ? 40 : 1 + seed % 7);
            using var journal = new LinkJournal(linkCapacity: 1024, deltaCapacity: 16384, namePoolCapacity: 1 << 20);
            model.Seed(journal);
            var remembered = new HashSet<ulong>();
            for (var round = 0; round < 12; round++)
            {
                ApplyRound(journal, model, random, remembered, $"seed {seed}, round {round}");
                AssertMatches(journal, model, $"seed {seed}, round {round}");
            }
        }
    }

    static void ApplyRound(LinkJournal journal, LinkOperations model, Random random, HashSet<ulong> remembered,
        string context)
    {
        var steps = Enumerable.Range(0, 1 + random.Next(12)).SelectMany(_ => model.Next()).ToArray();
        var records = journal.Number(steps.Select(step => step.Record));
        for (var start = 0; start < steps.Length;)
        {
            if (random.Next(4) == 0)
            {
                journal.Reopen();
                remembered.Clear();
            }

            var count = 1 + random.Next(steps.Length - start);
            var expected = steps[start..(start + count)].Select(step => (step.Record, Events: EventsOf(step, remembered))).ToArray();
            var actual = journal.ApplyNumbered(records[start..(start + count)]);
            AssertEvents(model, expected, actual, $"{context}, records {start} to {start + count - 1}");
            start += count;
        }
    }

    // A close record repeats its cycle, which only a process that saw the cycle begin recognizes.
    static string[] EventsOf(LinkOperations.Step step, HashSet<ulong> remembered)
    {
        var isKnown = remembered.Contains(step.Record.RecordNumber);
        if (step.Record.IsClose)
        {
            remembered.Remove(step.Record.RecordNumber);
        }
        else
        {
            remembered.Add(step.Record.RecordNumber);
        }

        return isKnown ? step.Events : step.RepeatedEvents;
    }

    static void AssertEvents(LinkOperations model, (UsnJournalEntry Record, string[] Events)[] expected,
        IReadOnlyList<FileChange> actual, string context)
    {
        // Renaming the one name of a file to itself is what a rename's close record does after a restart, as before links had rows.
        var remaining = actual.Where(change => change.Kind != FileChangeKind.Renamed || change.Path != change.PreviousPath).ToList();
        foreach (var (record, events) in expected)
        {
            Assert.IsGreaterThanOrEqualTo(events.Length, remaining.Count, $"{context}: missing {string.Join(", ", events)}");
            var raised = Describe(remaining[..events.Length]);
            remaining.RemoveRange(0, events.Length);
            if (record.IsClose && record.ParentRecordNumber == Deleted && model.TryFinish(record, raised[0]))
            {
                continue;
            }

            CollectionAssert.AreEquivalent(events, raised, $"{context}: expected {string.Join(", ", events)}; raised {string.Join(", ", raised)}");
        }

        Assert.IsEmpty(remaining, $"{context}: also raised {string.Join(", ", Describe(remaining))}");
    }

    static void AssertMatches(LinkJournal journal, LinkOperations model, string context)
    {
        for (var file = 0; file < model.FileCount; file++)
        {
            var record = FirstFile + (uint)file;
            CollectionAssert.AreEqual(model.ExpectedNames(file), journal.NamesOf(record),
                $"{context}, file {file}: expected {string.Join(", ", model.ExpectedNames(file))}; found {string.Join(", ", journal.NamesOf(record))}");
            var (size, lastWrite) = model.ExpectedKnown(file);
            foreach (var row in journal.Writer.LinksOf(record).Append(record).Where(row => journal.Block.RowAt(row).IsLive))
            {
                Assert.AreEqual((size, lastWrite),
                    (journal.Block.RowAt(row).SizeKnown, journal.Block.RowAt(row).LastWriteTimeKnown), $"{context}, file {file}, row {row}");
                Assert.AreEqual(RowFlags.None, journal.Block.RowAt(row).Flags & RowFlags.RenamePending, context);
            }
        }

        Assert.AreEqual(model.ExpectedCounts, journal.LiveCounts, context);
        journal.AssertSound();
    }
}
