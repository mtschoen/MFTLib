using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkJournal;
using static MFTLib.Tests.TestSupport.ObservedJournalSequences;

namespace MFTLib.Tests.Index;

/// <summary>
///     A process killed after any store of a journal change. Each test takes the block's bytes at every store, opens
///     each image, applies the journal again from the position the image holds, and expects the rows of an undisturbed
///     run. An image taken inside a change's bracket is rejected instead, so the root scans again.
/// </summary>
[TestClass]
public sealed class JournalMutatorLinkCrashTests
{
    static UsnJournalEntry[] Removed(string name, int pending) =>
        RemoveHardLinkWhileHeld(Linked, InB(name), Pending($"000{pending}"));

    static readonly Dictionary<string, UsnJournalEntry[]> Changes = new()
    {
        ["add"] = AddHardLink(Linked, InB("new")),
        ["remove a link row"] = RemoveHardLink(Linked, InB("b")),
        ["remove the first name"] = RemoveHardLink(Linked, InA("a")),
        ["add and remove one name"] = AddThenRemoveHardLink(Linked, InA("t")),
        ["remove and add one name"] = [.. RemoveHardLink(Linked, InB("b")), .. AddHardLink(Linked, InB("b"))],
        ["rename and move"] = Rename(Linked, InB("b"), InA("moved")),
        ["move"] = Move(Linked, InB("b"), FolderC),
        ["rename the first name"] = Rename(Linked, InA("a"), InB("moved")),
        ["rename in a ring"] = [.. Rename(Linked, InA("a"), InA("x")), .. Rename(Linked, InB("b"), InA("a")), .. Rename(Linked, InA("x"), InB("b"))],
        ["rename onto a link row"] = RenameOntoLinkOfSameFile(Linked, InA("a"), InB("b")),
        ["rename a link row onto the first name"] = RenameOntoLinkOfSameFile(Linked, InB("b"), InA("a")),
        ["two pending deletes, one finished"] = [.. Removed("b", 1)[..2], .. Removed("c", 2)],
        ["two pending deletes, both finished"] = [.. Removed("b", 1)[..2], .. Removed("c", 2), .. Removed("b", 1)[2..]],
        ["delete"] = RemoveLastLink(Linked, InB("b")),
        ["reuse"] = [.. RemoveLastLink(Linked, InB("b")), .. Create(Linked with { SequenceNumber = 4 }, InA("next"))],
        ["write and add"] = [JournalEntries.Create(FirstFile, 0, "w", UsnReason.DataExtend | UsnReason.HardLinkChange | UsnReason.Close,
            FileAttributes.Normal, FolderA, Linked.SequenceNumber)]
    };

    public static IEnumerable<object[]> ChangeNames => Changes.Keys.Select(name => new object[] { name });

    [TestMethod]
    [DynamicData(nameof(ChangeNames))]
    public void AKillAtEachStore_EndsWithTheRowsOfAnUndisturbedRun(string change)
    {
        using var journal = new LinkJournal(slotCapacity: 32, linkCapacity: 16, deltaCapacity: 64, namePoolCapacity: 4096);
        journal.Seed(Linked, InA("a"), InB("b"), InB("c"));
        var records = journal.Number(Changes[change]);

        var images = journal.ApplyRecordingEveryStore(records);

        var names = journal.NamesOf(FirstFile);
        var counts = journal.LiveCounts;
        var restarted = 0;
        for (var store = 0; store < images.Count; store++)
        {
            var context = $"{change}, killed at store {store} of {images.Count - 1}";
            if (journal.TryRestart(images[store]) is { } rejection)
            {
                Assert.AreEqual(BlockValidationResult.InconsistentRegions, rejection, context);
                continue;
            }

            restarted++;
            Replay(journal, records);
            CollectionAssert.AreEqual(names, journal.NamesOf(FirstFile), $"{context}: {string.Join(", ", journal.NamesOf(FirstFile))}");
            // A create stores its row and the counts apart, for a file with one name as before links had rows.
            if (change != "reuse")
            {
                Assert.AreEqual(counts, journal.LiveCounts, context);
            }

            journal.AssertSound();
        }

        Assert.IsGreaterThan(3, restarted, "most stores leave a block that opens");
    }

    [TestMethod]
    public void RandomOperations_KilledAnywhere_EndWithTheRowsOfTheModel()
    {
        for (var seed = 1; seed <= 60; seed++)
        {
            var random = new Random(seed);
            var model = new LinkOperations(random, files: 3, maximumLinks: 1 + seed % 6);
            using var journal = new LinkJournal(linkCapacity: 64, deltaCapacity: 512, slotCapacity: 32, namePoolCapacity: 1 << 14);
            model.Seed(journal);
            var records = journal.Number(Enumerable.Range(0, 8).SelectMany(_ => model.Next()).Select(step => step.Record));
            var images = journal.ApplyRecordingEveryStore(records);
            // The run itself finishes pending names in its own order; replays are compared with it, and it with the model by the model test.
            var expected = Enumerable.Range(0, 3).Select(file => journal.NamesOf(FirstFile + (uint)file)).ToArray();
            for (var kill = 0; kill < 12; kill++)
            {
                var store = random.Next(images.Count);
                if (journal.TryRestart(images[store]) is { } rejection)
                {
                    Assert.AreEqual(BlockValidationResult.InconsistentRegions, rejection);
                    continue;
                }

                Replay(journal, records);
                for (var file = 0; file < 3; file++)
                {
                    CollectionAssert.AreEqual(expected[file], journal.NamesOf(FirstFile + (uint)file),
                        $"seed {seed}, file {file}, killed at store {store}: expected {string.Join(", ", expected[file])}; found {string.Join(", ", journal.NamesOf(FirstFile + (uint)file))}");
                }

                journal.AssertSound();
            }
        }
    }

    /// <summary>NTFS writes one record for both, so only the note says what the interrupted attempt was doing.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void ANoteOnThePosition_DecidesTheRecord_AndOneBehindItDoesNot(bool isStandingOnIt)
    {
        using var journal = new LinkJournal();
        journal.Seed(Linked, InA("a"), InB("b"));
        var records = journal.Number(AddHardLink(Linked, InB("b")));
        journal.Writer.NoteLinkChange(new UsnJournalCursor(JournalIdentifier, records[0].Usn),
            new LinkChangeNote(records[0].Usn, LinkChangeKind.Added));
        if (!isStandingOnIt)
        {
            journal.Writer.SetJournalCursor(new UsnJournalCursor(JournalIdentifier, records[0].Usn + 1));
        }

        var changes = Describe(journal.ApplyNumbered(records));

        CollectionAssert.AreEqual(isStandingOnIt ? [] : new[] { "Deleted B/b" }, changes);
    }

    // The journal read of a restarted process begins at the stored position.
    static void Replay(LinkJournal journal, UsnJournalEntry[] records)
    {
        var position = journal.Block.Header.UsnNextUsn;
        journal.ApplyNumbered([.. records.Where(record => record.Usn >= position)]);
    }
}
