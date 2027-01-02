using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkJournal;
using static MFTLib.Tests.TestSupport.ObservedJournalSequences;

namespace MFTLib.Tests.Index;

/// <summary>Every row of the journal table of MFTLib issue 1823, on a synthetic block that holds every name.</summary>
[TestClass]
public sealed class JournalMutatorLinkRuleTests : IDisposable
{
    readonly LinkJournal _journal = new();

    public void Dispose() => _journal.Dispose();

    static UsnJournalEntry Record(JournalLink link, UsnReason reason, ushort sequence = 3) =>
        JournalEntries.Create(FirstFile, 0, link.Name, reason, FileAttributes.Archive, link.ParentRecordNumber, sequence, Moment);

    void AssertNames(params string[] names)
    {
        CollectionAssert.AreEqual(names, _journal.NamesOf(FirstFile));
        _journal.AssertSound();
    }

    [TestMethod]
    public void ALinkAddedToAFileWithOneName_IsANewRowWithTheFilesData()
    {
        _journal.Seed(Linked, InA("a"));

        CollectionAssert.AreEqual(new[] { "Created B/b" }, _journal.Apply(AddHardLink(Linked, InB("b"))));

        AssertNames("A/a", "B/b");
        var row = _journal.Writer.LinksOf(FirstFile).Single();
        Assert.AreEqual(Size, _journal.Block.RowAt(row).Size);
        Assert.AreEqual(Moment.Ticks, _journal.Block.RowAt(row).ModifiedTicks);
        Assert.AreEqual(Linked.SequenceNumber, _journal.Block.FileSequenceAt(row));
        Assert.AreEqual((Folders + 2, 1u), _journal.LiveCounts);
    }

    [TestMethod]
    [DataRow("a", "B/b")]
    [DataRow("b", "A/a")]
    public void ARemovedLink_LosesItsRowAndKeepsTheOther(string removed, string left)
    {
        _journal.Seed(Linked, InA("a"), InB("b"));
        var link = removed == "a" ? InA("a") : InB("b");

        CollectionAssert.AreEqual(new[] { $"Deleted {(removed == "a" ? "A" : "B")}/{removed}" }, _journal.Apply(RemoveHardLink(Linked, link)));

        AssertNames(left);
        Assert.AreEqual((Folders + 1, 1u), _journal.LiveCounts);
    }

    [TestMethod]
    public void AddAndRemoveOfOneName_InOneBatchAndAcrossBatches_EndWhereTheyBegan()
    {
        _journal.Seed(Linked, InA("a"));

        CollectionAssert.AreEqual(new[] { "Created B/b", "Deleted B/b" }, _journal.Apply(AddThenRemoveHardLink(Linked, InB("b"))));
        AssertNames("A/a");
        CollectionAssert.AreEqual(new[] { "Created B/b" }, _journal.Apply(AddHardLink(Linked, InB("b"))));
        CollectionAssert.AreEqual(new[] { "Deleted B/b" }, _journal.Apply(RemoveHardLink(Linked, InB("b"))));
        AssertNames("A/a");
    }

    /// <summary>The bits an open cycle already reported, a create's or a rename's, do not make the record an echo or a rename.</summary>
    [TestMethod]
    public void AHardLinkRecordThatRepeatsOlderReasons_IsOnlyALinkChange()
    {
        CollectionAssert.AreEqual(new[] { "Created A/a", "Created B/b" }, _journal.Apply(
            [Record(InA("a"), UsnReason.FileCreate)],
            [Record(InB("b"), UsnReason.FileCreate | UsnReason.HardLinkChange | UsnReason.Close)]));
        CollectionAssert.AreEqual(new[] { "Renamed A/c from A/a", "Deleted B/b" }, _journal.Apply(
            [Record(InA("a"), UsnReason.RenameOldName), Record(InA("c"), UsnReason.RenameNewName)],
            [Record(InB("b"), UsnReason.RenameNewName | UsnReason.HardLinkChange | UsnReason.Close)]));

        AssertNames("A/c");
    }

    [TestMethod]
    public void AHardLinkRecordOfAFileWithNoRow_WritesNothingAndIsCounted()
    {
        var records = _journal.Number(AddHardLink(Linked, InB("b")));

        var result = _journal.ApplyUntilRefusal(records);

        Assert.IsEmpty(result.Changes);
        Assert.AreEqual(1, result.SkippedLinkChanges);
        AssertNames();
        CollectionAssert.AreEqual(new[] { "Modified B/b" }, _journal.Apply([Record(InB("b"), UsnReason.DataExtend)]));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "one batch")]
    [DataRow(true, DisplayName = "split inside the pair")]
    public void ARename_MovesTheNamedRowOnly(bool split)
    {
        _journal.Seed(Linked, InA("a"), InB("b"), InB("c"));
        var records = _journal.Number(Rename(Linked, InB("b"), InA("d")));

        var changes = split
            ? [.. Describe(_journal.ApplyNumbered(records[..1])), .. Describe(_journal.ApplyNumbered(records[1..]))]
            : Describe(_journal.ApplyNumbered(records));

        CollectionAssert.AreEqual(new[] { "Renamed A/d from B/b" }, changes);
        AssertNames("A/a", "A/d", "B/c");
    }

    [TestMethod]
    public void ARenamePairSplitByARestart_StillMovesTheFlaggedRow()
    {
        _journal.Seed(Linked, InA("a"), InB("b"), InB("c"));
        var records = _journal.Number(Rename(Linked, InB("b"), InA("d")));
        Assert.IsEmpty(_journal.ApplyNumbered(records[..1]));

        _journal.Reopen();

        CollectionAssert.AreEqual(new[] { "Renamed A/d from B/b" }, Describe(_journal.ApplyNumbered(records[1..])));
        AssertNames("A/a", "A/d", "B/c");
    }

    [TestMethod]
    [DataRow(true, DisplayName = "the first name")]
    [DataRow(false, DisplayName = "a link row")]
    public void ACaseOnlyRename_RenamesTheFlaggedRowInsteadOfDeletingIt(bool firstName)
    {
        _journal.Seed(Linked, InA("name"), InB("name"));
        var link = firstName ? InA("name") : InB("name");
        var folder = firstName ? "A" : "B";

        CollectionAssert.AreEqual(new[] { $"Renamed {folder}/NAME from {folder}/name" }, _journal.Apply(CaseOnlyRename(Linked, link, "NAME")));

        AssertNames(firstName ? ["A/NAME", "B/name"] : ["A/name", "B/NAME"]);
    }

    /// <summary>A crash can leave the flagged row under the new parent; it is then its own rename target.</summary>
    [TestMethod]
    public void AFlaggedRowThatAlreadyHasTheTargetName_IsNotDeleted()
    {
        _journal.Seed(Linked, InA("a"), InB("b"));
        var row = _journal.Writer.LinksOf(FirstFile).Single();
        _journal.Writer.SetRenamePending(row, pending: true);

        CollectionAssert.AreEqual(new[] { "Renamed B/b from B/b" }, _journal.Apply([Record(InB("b"), UsnReason.RenameNewName)]));

        AssertNames("A/a", "B/b");
        Assert.AreEqual(RowFlags.None, _journal.Writer.ReadRowFlags(row) & RowFlags.RenamePending);
    }

    [TestMethod]
    [DataRow("a", "b", "B/b")]
    [DataRow("b", "a", "A/a")]
    public void ARenameOntoAnotherLinkOfTheFile_DeletesTheRenamedRow(string from, string to, string left)
    {
        _journal.Seed(Linked, InA("a"), InB("b"));
        JournalLink Link(string name) => name == "a" ? InA(name) : InB(name);

        CollectionAssert.AreEqual(new[] { $"Deleted {(from == "a" ? "A" : "B")}/{from}" },
            _journal.Apply(RenameOntoLinkOfSameFile(Linked, Link(from), Link(to))));

        AssertNames(left);
        Assert.AreEqual((Folders + 1, 1u), _journal.LiveCounts);
    }

    [TestMethod]
    public void ANewNameWithNoFlaggedRow_RenamesAFileWithOneName_AndAddsToAFileWithSeveral()
    {
        _journal.Seed(Linked, InA("a"));
        CollectionAssert.AreEqual(new[] { "Renamed A/x from A/a" }, _journal.Apply([Record(InA("x"), UsnReason.RenameNewName | UsnReason.Close)]));
        AssertNames("A/x");

        _journal.Apply(AddHardLink(Linked, InB("b")));
        CollectionAssert.AreEqual(new[] { "Created B/y" }, _journal.Apply([Record(InB("y"), UsnReason.RenameNewName | UsnReason.Close)]));
        AssertNames("A/x", "B/b", "B/y");
        Assert.IsEmpty(_journal.Apply([Record(InB("y"), UsnReason.RenameNewName | UsnReason.Close)]));
        AssertNames("A/x", "B/b", "B/y");
    }

    /// <summary>A lost new-name record must not let a later rename move the wrong row.</summary>
    [TestMethod]
    public void AnOldName_TakesTheFlagFromAnEarlierRow()
    {
        _journal.Seed(Linked, InA("a"), InB("b"));

        CollectionAssert.AreEqual(new[] { "Renamed B/c from B/b" },
            _journal.Apply([Record(InA("a"), UsnReason.RenameOldName)], Rename(Linked, InB("b"), InB("c"))));

        AssertNames("A/a", "B/c");
    }

    [TestMethod]
    public void AnOldNameWithAnOutOfRangeParent_ClearsTheFlagInsteadOfRenamingARealLink()
    {
        _journal.Seed(Linked, InA("a"), InB("b"));
        var wideParent = InA("a") with { ParentRecordNumber = (1UL << 32) | FolderA };

        var changes = _journal.Apply([Record(InA("a"), UsnReason.RenameOldName)],
            [Record(wideParent, UsnReason.RenameOldName), Record(InB("c"), UsnReason.RenameNewName)]);

        CollectionAssert.AreEqual(new[] { "Created B/c" }, changes);
        AssertNames("A/a", "B/b", "B/c");
    }

    [TestMethod]
    public void ALinkedRenameThatRunsOutOfNameSpace_LeavesBothNamesForRetry()
    {
        using var journal = new LinkJournal(namePoolCapacity: 128);
        journal.Seed(Linked, InA("a"), InB("b"));
        var records = journal.Number(Rename(Linked, InB("b"), InB(new string('x', 192))));

        var result = journal.ApplyUntilRefusal(records);

        Assert.AreEqual(WriteRefusal.NamePool, result.Refusal?.Reason);
        Assert.AreEqual(1, result.Refusal?.Index);
        Assert.IsEmpty(result.Changes);
        CollectionAssert.AreEqual(new[] { "A/a", "B/b" }, journal.NamesOf(FirstFile));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "all names live")]
    [DataRow(true, DisplayName = "first name deleted")]
    public void AWrite_UpdatesAndReportsEveryLiveName(bool firstNameDeleted)
    {
        _journal.Seed(Linked, InA("a"), InB("b"), InB("c"));
        if (firstNameDeleted)
        {
            _journal.Apply(RemoveHardLink(Linked, InA("a")));
        }

        var changes = _journal.Apply([Record(InB("b"), UsnReason.DataExtend), Record(InB("b"), UsnReason.DataExtend | UsnReason.Close)]);

        CollectionAssert.AreEquivalent(firstNameDeleted
            ? new[] { "Modified B/b", "Modified B/c" }
            : ["Modified A/a", "Modified B/b", "Modified B/c"], changes);
        foreach (var row in _journal.Writer.LinksOf(FirstFile))
        {
            Assert.IsFalse(_journal.Block.RowAt(row).SizeKnown);
            Assert.IsFalse(_journal.Block.RowAt(row).LastWriteTimeKnown);
        }
    }

    [TestMethod]
    public void ALinkRecordWithAnUnreportedWrite_ReportsBoth()
    {
        _journal.Seed(Linked, InA("a"));

        CollectionAssert.AreEqual(new[] { "Created B/b", "Modified A/a" },
            _journal.Apply([Record(InB("b"), UsnReason.DataExtend | UsnReason.HardLinkChange | UsnReason.Close)]));

        Assert.IsFalse(_journal.Block.RowAt(_journal.Writer.LinksOf(FirstFile).Single()).SizeKnown);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "all names live")]
    [DataRow(true, DisplayName = "first name deleted")]
    public void ADelete_DeletesEveryRemainingRow(bool firstNameDeleted)
    {
        _journal.Seed(Linked, InA("a"), InB("b"), InB("c"));
        if (firstNameDeleted)
        {
            _journal.Apply(RemoveHardLink(Linked, InA("a")));
        }

        var changes = _journal.Apply(RemoveLastLink(Linked, InB("b")));

        CollectionAssert.AreEquivalent(firstNameDeleted
            ? new[] { "Deleted B/b", "Deleted B/c" }
            : ["Deleted A/a", "Deleted B/b", "Deleted B/c"], changes);
        AssertNames();
        Assert.AreEqual((Folders, 0u), _journal.LiveCounts);
    }

    [TestMethod]
    public void ALinkRemovedWhileHeld_IsPendingUntilItsHandleCloses()
    {
        _journal.Seed(Linked, InA("a"), InB("b"));
        var records = _journal.Number(RemoveHardLinkWhileHeld(Linked, InB("b"), Pending("000B")));

        CollectionAssert.AreEqual(new[] { "DeletePending B/b" }, Describe(_journal.ApplyNumbered(records[..2])));
        AssertNames("A/a", "[B/b]");
        Assert.AreEqual((Folders + 1, 1u), _journal.LiveCounts);
        CollectionAssert.AreEqual(new[] { "Deleted B/b" }, Describe(_journal.ApplyNumbered(records[2..])));

        AssertNames("A/a");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TwoPendingDeletes_AreFinishedOnePerRecord(bool restart)
    {
        _journal.Seed(Linked, InA("a"), InB("b"), InB("c"));
        var first = _journal.Number(RemoveHardLinkWhileHeld(Linked, InA("a"), Pending("0001")));
        var second = _journal.Number(RemoveHardLinkWhileHeld(Linked, InB("b"), Pending("0002")));
        _journal.ApplyNumbered([.. first[..2], .. second[..2]]);
        AssertNames("B/c", "[A/a]", "[B/b]");
        if (restart)
        {
            _journal.Reopen();
        }

        Assert.HasCount(1, _journal.ApplyNumbered(second[2..]));
        Assert.HasCount(2, _journal.NamesOf(FirstFile));
        Assert.HasCount(1, _journal.ApplyNumbered(first[2..]));

        AssertNames("B/c");
        Assert.IsEmpty(_journal.Apply([Record(Pending("0003"), UsnReason.HardLinkChange | UsnReason.Close)]));
        AssertNames("B/c");
    }

    /// <summary>Not observed live: the last name goes while a handle holds it, after the others.</summary>
    [TestMethod]
    public void TheLastNamesRemovedWhileHeld_GoWithTheFile()
    {
        _journal.Seed(Linked, InA("a"), InB("b"));

        var changes = _journal.Apply(RemoveHardLinkWhileHeld(Linked, InA("a"), Pending("0001"))[..2],
            RemoveHardLinkWhileHeld(Linked, InB("b"), Pending("0002"))[..2], RemoveLastLink(Linked, Pending("0002")));

        CollectionAssert.AreEquivalent(new[] { "DeletePending A/a", "DeletePending B/b", "Deleted A/a", "Deleted B/b" }, changes);
        AssertNames();
    }

    /// <summary>A scan that ran while a link was held gives it a row under $Deleted, which the closing record removes.</summary>
    [TestMethod]
    public void ANameTheScanFoundUnderDeleted_IsRemovedByItsRecord()
    {
        _journal.Seed(Linked, InA("a"), Pending("0001"));

        CollectionAssert.AreEqual(new[] { "Deleted $Extend/$Deleted/0001" },
            _journal.Apply([Record(Pending("0001"), UsnReason.HardLinkChange | UsnReason.Close)]));

        AssertNames("A/a");
    }

    [TestMethod]
    public void ANewFileOnTheRecord_RemovesTheOldFilesLinksFirst()
    {
        _journal.Seed(Linked, InA("a"), InB("b"), InB("c"));

        var changes = _journal.Apply([Record(InA("new"), UsnReason.FileCreate | UsnReason.Close, sequence: 4)]);

        CollectionAssert.AreEquivalent(new[] { "Deleted B/b", "Deleted B/c", "Created A/new" }, changes);
        Assert.AreEqual("Created A/new", changes[^1]);
        AssertNames("A/new");
        Assert.AreEqual((Folders + 1, 1u), _journal.LiveCounts);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "both names live")]
    [DataRow(true, DisplayName = "first name deleted")]
    public void RecordsOfAnEarlierFile_LeaveTheRowsAlone(bool firstNameDeleted)
    {
        var newer = Linked with { SequenceNumber = 4 };
        _journal.Seed(newer, InA("a"), InB("b"));
        if (firstNameDeleted)
        {
            _journal.Apply(RemoveHardLink(newer, InA("a")));
        }

        var before = _journal.NamesOf(FirstFile);

        Assert.IsEmpty(_journal.Apply(RemoveHardLink(Linked, InB("b")), Rename(Linked, InB("b"), InB("x")),
            [Record(InB("b"), UsnReason.DataExtend | UsnReason.Close)], RemoveLastLink(Linked, InB("b"))));

        CollectionAssert.AreEqual(before, _journal.NamesOf(FirstFile));
        Assert.IsTrue(_journal.Block.RowAt(_journal.Writer.LinksOf(FirstFile).Single()).SizeKnown);
    }

    /// <summary>After a restart the rest of a create cycle still carries the create reason, and can name any link.</summary>
    [TestMethod]
    public void TheRestOfACreateCycleAfterARestart_KeepsEveryName()
    {
        _journal.Apply([Record(InA("a"), UsnReason.FileCreate)]);
        _journal.Apply(AddHardLink(Linked, InB("b")));
        _journal.Reopen();

        CollectionAssert.AreEquivalent(new[] { "Modified A/a", "Modified B/b" },
            _journal.Apply([Record(InB("b"), UsnReason.FileCreate | UsnReason.DataExtend | UsnReason.Close)]));

        AssertNames("A/a", "B/b");
    }

    [TestMethod]
    public void AFullLinkRegion_RefusesTheAddAndTheSameRecordAppliesAfterTheGrowth()
    {
        using var journal = new LinkJournal(linkCapacity: 1);
        journal.Seed(Linked, InA("a"), InB("b"));
        var records = journal.Number(AddHardLink(Linked, InB("c")), AddHardLink(Linked, InB("d")));

        var result = journal.ApplyUntilRefusal(records);

        Assert.AreEqual(new JournalRefusal { Index = 0, Reason = WriteRefusal.Links, Growable = true }, result.Refusal);
        Assert.IsEmpty(result.Changes);
        journal.Grow(WriteRefusal.Links);
        CollectionAssert.AreEqual(new[] { "Created B/c" }, Describe(journal.ApplyNumbered(records[..1])));
        CollectionAssert.AreEqual(new[] { "A/a", "B/b", "B/c" }, journal.NamesOf(FirstFile));
    }

    /// <summary>A delete that runs out of room halfway keeps the events of the rows it deleted, and continues after the growth.</summary>
    [TestMethod]
    public void ADeleteRefusedHalfway_ReportsEachRowOnce()
    {
        using var journal = new LinkJournal(deltaCapacity: 4);
        journal.Seed(Linked, InA("a"), InB("b"));
        journal.Apply(RemoveHardLinkWhileHeld(Linked, InB("b"), Pending("0001"))[..2]);
        journal.Apply(RenameOldAndNew("a", "z"));
        var records = journal.Number(RemoveLastLink(Linked, InA("z")));

        var refused = journal.ApplyUntilRefusal(records);
        Assert.AreEqual(WriteRefusal.Delta, refused.Refusal?.Reason);
        journal.Grow(WriteRefusal.Delta);
        var rest = journal.ApplyNumbered(records);

        CollectionAssert.AreEquivalent(new[] { "Deleted A/z", "Deleted B/b" }, Describe([.. refused.Changes, .. rest]));
        Assert.IsEmpty(journal.NamesOf(FirstFile));
    }

    static UsnJournalEntry[] RenameOldAndNew(string before, string after) => Rename(Linked, InA(before), InA(after))[..2];

    [TestMethod]
    [DataRow(true, DisplayName = "hard-link change")]
    [DataRow(false, DisplayName = "rename")]
    public void AParentNumberPastThirtyTwoBits_IsRefusedForGood(bool isLinkChange)
    {
        var reason = isLinkChange ? UsnReason.HardLinkChange : UsnReason.RenameNewName;
        _journal.Seed(Linked, InA("a"), InB("b"));
        var records = _journal.Number([Record(new JournalLink(1UL << 40, "far"), reason | UsnReason.Close)]);

        Assert.AreEqual(new JournalRefusal { Index = 0, Reason = WriteRefusal.Slots, Growable = false }, _journal.ApplyUntilRefusal(records).Refusal);
        AssertNames("A/a", "B/b");
    }

    [TestMethod]
    public void AFileWith40Links_ChangesOneRowPerNameAndAllForAWrite()
    {
        _journal.Seed(Linked, [.. Enumerable.Range(0, 40).Select(index => InB($"n{index}"))]);

        Assert.HasCount(40, _journal.Apply([Record(InB("n7"), UsnReason.BasicInfoChange | UsnReason.Close)]));
        CollectionAssert.AreEqual(new[] { "Deleted B/n20" }, _journal.Apply(RemoveHardLink(Linked, InB("n20"))));
        Assert.HasCount(39, _journal.NamesOf(FirstFile));
        Assert.AreEqual((Folders + 39, 1u), _journal.LiveCounts);
    }
}
