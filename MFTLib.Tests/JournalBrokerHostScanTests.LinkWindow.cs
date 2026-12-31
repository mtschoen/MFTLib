using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class JournalBrokerHostScanTests
{
    const UsnReason Toggle = UsnReason.HardLinkChange | UsnReason.Close;
    static readonly FileLinkName Original = new(5, "file.txt");
    static readonly FileLinkName Added = new(5, "other.txt");

    static BrokerHostOptions Window(UsnJournalEntry[] history, Func<ulong, CancellationToken, FileLinksAnswer?> query,
        string scanned = "file.txt", ushort flags = 0x4001)
    {
        var scanning = true;
        return new BrokerHostOptions
        {
            QueryCursor = _ => scanning ? Armed : Armed with { NextUsn = 1100 },
            ScanVolume = (_, _, _, _, _, _) =>
            {
                scanning = false;
                return [[ScanRecord(5, ".", 3), ScanRecord(20, scanned, flags)]];
            },
            ReadJournal = (_, since, _) => since == Armed
                ? (history, since with { NextUsn = 1100 })
                : ([], since),
            QueryLinks = query
        };
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Window_Toggle_RestoresTheNamesBeforeReplayAndBuildsTheirPostings(bool added)
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var queries = new List<ulong>();
        var block = section.Block;
        var options = Window([JournalEntries.Create(20, 1020, Added.Name, Toggle)], (reference, _) =>
        {
            Assert.IsFalse(block.Header.IsComplete);
            queries.Add(reference);
            return new FileLinksAnswer(added ? [Original, Added] : [Original], 1020);
        }, added ? Added.Name : Original.Name, 1);
        var frames = await ScanAsync(BrokerHostFactory.Create(options), section);

        AssertCompletedWithoutError(frames);
        Assert.AreSequenceEqual([20UL], queries);
        var writer = new BlockWriter(section.Block);
        Assert.IsTrue(writer.TryFindFileRow(20, 5, Original.Name, out _));
        Assert.AreEqual(!added, writer.TryFindFileRow(20, 5, Added.Name, out _));
        Assert.AreEqual(added ? 2u : 3u, section.Block.Header.PostingBaseRowCount);
        Assert.AreEqual(Armed.NextUsn, section.Block.Header.UsnNextUsn);
    }

    [TestMethod]
    public async Task Window_AnswerAfterTip_ReadsThroughItsUsnBeforeUndoingRenameOntoALink()
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var options = Window([], (_, _) => new FileLinksAnswer([Added], 1120), Added.Name) with
        {
            ReadJournal = (_, since, _) => since == Armed
                ? ([JournalEntries.Create(20, 1050, Original.Name, UsnReason.RenameOldName)], Armed with { NextUsn = 1100 })
                : ([JournalEntries.Create(20, 1120, Added.Name, UsnReason.RenameNewName)], Armed with { NextUsn = 1200 })
        };
        var reads = new List<long>();
        var host = BrokerHostFactory.Create(options with
        {
            ReadJournal = (volume, since, count) =>
            {
                reads.Add(since.NextUsn);
                return options.ReadJournal!(volume, since, count);
            }
        });
        var frames = await ScanAsync(host, section);
        AssertCompletedWithoutError(frames);
        Assert.Contains(1100L, reads);
        Assert.AreEqual(Original.Name, NamePool.ReadRowName(section.Block, 20).ToString());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Window_Contradiction_QueriesOnceMoreThenRejectsAnInconsistentScan(bool retryWorks)
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var answers = new Queue<FileLinksAnswer>([new([Original], 1050), new(retryWorks ? [Added] : [Original], 1050)]);
        var options = Window([
            JournalEntries.Create(20, 1040, Original.Name, UsnReason.RenameOldName),
            JournalEntries.Create(20, 1050, Added.Name, UsnReason.RenameNewName)
        ], (_, _) => answers.Dequeue());
        var frames = await ScanAsync(BrokerHostFactory.Create(options), section);
        Assert.IsEmpty(answers);
        Assert.AreEqual(retryWorks ? BrokerFrameKind.ScanCompleted : BrokerFrameKind.Error, frames[^1].Kind);
        Assert.AreEqual(retryWorks, section.Block.Header.IsComplete);
    }

    [TestMethod]
    public void Window_TwoRenamesOfBaseLinks_ReplayKeepsBothNames()
    {
        using var block = TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: 32, rootRow: 5, linkCapacity: 8);
        var writer = new BlockWriter(block);
        var data = new RowColumns(5, RowFlags.InUse, 32, 100, DateTime.UnixEpoch.Ticks, 1);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(5, ".", data with { Flags = RowFlags.InUse | RowFlags.Directory }));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(20, "C", data));
        Assert.AreEqual(WriteRefusal.None, writer.TryAddLinkRow(20, "A", data, out _));
        UsnJournalEntry[] history =
        [
            JournalEntries.Create(20, 1010, "A", UsnReason.RenameOldName, sequenceNumber: 1),
            JournalEntries.Create(20, 1020, "C", UsnReason.RenameNewName, sequenceNumber: 1),
            JournalEntries.Create(20, 1030, "B", UsnReason.RenameOldName, sequenceNumber: 1),
            JournalEntries.Create(20, 1040, "A", UsnReason.RenameNewName, sequenceNumber: 1)
        ];
        var tip = Armed with { NextUsn = 1100 };
        var volume = new ScriptedVolumeAccess
        {
            CursorQuery = _ => tip,
            JournalRead = (_, _, _) => (history, tip),
            QueryLinks = (_, _) => new FileLinksAnswer([new(5, "C"), new(5, "A")], 1040)
        };
        var token = TestContext.CancellationToken;
        using var source = volume.OpenVolumeScan('T', new ParseThreadAllowance(1), default, new MftScanOptions(), 0, token);
        var window = new ScanWindow('T', Armed, volume, source, new RecordingOperationReporter(), token);
        Assert.AreEqual(0L, window.Restore(writer));
        writer.SetJournalCursor(Armed);
        writer.Complete(DateTime.UnixEpoch, null, cancellationToken: token);
        var root = new RootBlock(new VolumeKey('T'), block, Index.TestRootDirectory.For('T'));
        var result = new JournalMutator(writer).ApplyUntilRefusal(root, history, 0, tip);
        Assert.IsNull(result.Refusal);
        Assert.IsTrue(writer.TryFindFileRow(20, 5, "C", out _));
        Assert.IsTrue(writer.TryFindFileRow(20, 5, "A", out _));
        Assert.AreEqual((3u, 1u), BlockHeader.ReadLiveCounts(in block.Header));
    }

    [TestMethod]
    public async Task Window_MoveThenOldDirectoryDeleted_RestoresItsHistoricalParent()
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var options = Window([
            JournalEntries.Create(20, 1010, Original.Name, UsnReason.RenameOldName, parentRecordNumber: 40),
            JournalEntries.Create(20, 1020, Original.Name, UsnReason.RenameNewName),
            JournalEntries.Create(40, 1030, "old", UsnReason.FileDelete | UsnReason.Close, FileAttributes.Directory)
        ], (_, _) => new FileLinksAnswer([Original], 1020));
        AssertCompletedWithoutError(await ScanAsync(BrokerHostFactory.Create(options), section));
        Assert.AreEqual(40u, section.Block.RowAt(20).ParentRow);
    }

    [TestMethod]
    public async Task Window_WindowsTipQueryFails_ReportsProvenRecreation()
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        using var observation = JournalIsolation.OverrideJournalWindow(_ =>
            new SyntheticJournalWindow(8, 0, 3000, 4096, 32768));
        var scanned = false;
        var options = new BrokerHostOptions
        {
            QueryCursor = _ => scanned ? throw new System.ComponentModel.Win32Exception(1178) : Armed,
            ScanVolume = (_, _, _, _, _, _) =>
            {
                scanned = true;
                return [[ScanRecord(5, ".", 3), ScanRecord(20, Original.Name)]];
            }
        };
        AssertScanReadyThen(await ScanAsync(BrokerHostFactory.Create(options), section), BrokerFrameKind.CatchUpLost);
    }

    [TestMethod]
    public async Task Window_CreatedDuringScan_RemovesAllNamesBeforePosting()
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var options = Window([JournalEntries.Create(20, 1010, Original.Name, UsnReason.FileCreate),
            JournalEntries.Create(20, 1020, Added.Name, Toggle)], (_, _) => new FileLinksAnswer([Original, Added], 1020));
        AssertCompletedWithoutError(await ScanAsync(BrokerHostFactory.Create(options), section));
        Assert.IsFalse(section.Block.RowAt(20).IsInUse);
        Assert.AreEqual((1u, 0u), BlockHeader.ReadLiveCounts(in section.Block.Header));
        Assert.AreEqual(1u, section.Block.Header.PostingBaseRowCount);
    }

    [TestMethod]
    public void Window_CancelledDuringLayout_DiscardsTheAttemptBeforePosting()
    {
        using var cancellation = new CancellationTokenSource();
        var cancel = (Action)cancellation.Cancel;
        var volume = new ScriptedVolumeAccess
        {
            CursorQuery = _ => Armed with { NextUsn = 1100 },
            JournalRead = (_, _, _) => ([JournalEntries.Create(20, 1020, Added.Name, Toggle)], Armed with { NextUsn = 1100 }),
            RecordBatches = (_, _, _, _, _, _) => [[ScanRecord(5, ".", 3), ScanRecord(20, Original.Name)]],
            QueryLinks = (_, _) =>
            {
                cancel();
                return new FileLinksAnswer([Original], 1020);
            }
        };
        var token = cancellation.Token;
        using var source = volume.OpenVolumeScan('T', new ParseThreadAllowance(1), default, new MftScanOptions(), 0, token);
        var reporter = new RecordingOperationReporter();
        var reporting = new BlockWriteReporting(null, reporter)
        {
            Window = new ScanWindow('T', Armed, volume, source, reporter, token)
        };
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var block = section.Block;
        Assert.ThrowsExactly<OperationCanceledException>(() => MftBlockScan.WriteToBlock(block,
            new BlockStamp(Armed, new FakeTimeProvider()), source, new MftScanOptions(), reporting, token));
        Assert.IsFalse(block.Header.IsComplete);
        Assert.AreEqual(0u, block.Header.PostingBaseRowCount);
    }

    [TestMethod]
    public async Task Window_GoneFile_UsesItsJournalDeleteToRestoreTheRemovedLink()
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        var options = Window([JournalEntries.Create(20, 1020, Added.Name, Toggle),
            JournalEntries.Create(20, 1040, Original.Name, UsnReason.FileDelete)], (_, _) => null);
        AssertCompletedWithoutError(await ScanAsync(BrokerHostFactory.Create(options), section));
        Assert.AreEqual(1u, section.Block.LinkRowCount);
    }

    [TestMethod]
    [DataRow("query", 7, 100, BrokerFrameKind.Error)]
    [DataRow("journal", 7, 100, BrokerFrameKind.Error)]
    [DataRow("journal", 7, 1200, BrokerFrameKind.CatchUpLost)]
    [DataRow("query", 8, 100, BrokerFrameKind.CatchUpLost)]
    [DataRow("stalled", 7, 100, BrokerFrameKind.Error)]
    [DataRow("missing", 7, 100, BrokerFrameKind.Error)]
    public async Task Window_Failure_UsesOnlyTheJournalObservation(string fault, int identifier, int first, object terminal)
    {
        using var section = new RecordingBlockSectionWriter(new FakeTimeProvider());
        using var observation = JournalIsolation.OverrideJournalWindow(_ =>
            new SyntheticJournalWindow((ulong)identifier, first, 3000, 4096, 32768));
        var options = Window([JournalEntries.Create(20, 1020, Added.Name, Toggle)],
            (_, _) => fault == "missing" ? null : throw new UnauthorizedAccessException("layout denied"));
        options = fault switch
        {
            "journal" => options with { ReadJournal = (_, _, _) => throw new IOException("read denied") },
            "stalled" => options with { ReadJournal = (_, since, _) => ([], since) },
            _ => options
        };
        var frames = await ScanAsync(BrokerHostFactory.Create(options), section);
        Assert.AreEqual((BrokerFrameKind)terminal, frames[^1].Kind);
        Assert.AreEqual((BrokerFrameKind)terminal == BrokerFrameKind.CatchUpLost, section.Block.Header.IsComplete);
    }
}
