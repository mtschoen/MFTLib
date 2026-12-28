using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests;

public partial class JournalBrokerHostRealSeamsTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task ServeAsync_StartWatch_ReusesOneLookupVolumeThroughCatchUp()
    {
        using var image = new TempFile();
        var records = MftDumpFixture.StandardRecords();
        SyntheticNtfsImage.Write(image.Path, MftDumpFixture.Build((int)DefaultRecordSize, 12, records));
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(DefaultRecordSize);
        var opened = new ConcurrentQueue<SafeFileHandle>();
        var imagePath = image.Path;
        FileUtilities.Hooks._getVolumeHandle = _ =>
        {
            var handle = File.OpenHandle(imagePath, share: FileShare.ReadWrite);
            opened.Enqueue(handle);
            return handle;
        };
        JournalQueryFake.Serve(journalIdentifier: 7, nextUsn: 150);
        using var idlePipe = await IdleUsnPipe.CreateAsync();
        const uint hardLinkChange = (uint)UsnReason.HardLinkChange;
        const ulong sequenceOne = 1UL << 48;
        var readers = new ConcurrentQueue<MftInlineReaderHandle>();
        var nativeRead = MFTLibNative.Hooks._readMftInlineContent;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            readers.Enqueue(reader);
            nativeRead(reader, ref call, out result);
        };
        QueuedUsnReads.Queue(UsnReadBuffers.Build(120, (sequenceOne | 7, 5, 101, hardLinkChange, "removed.txt")));
        var token = TestContext.CancellationToken;
        await using var harness = new HostChannelHarness(cancellationToken: token,
            host: JournalBrokerHost.CreateDefault(new FakeTimeProvider()));
        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7, 100));

        await AssertSingleFileNameBatchAsync(pipe, 120,
            new FileNameResolution(7, 1, FileNameLookupOutcome.Resolved, 6, "Notes.txt"), token);
        await HostChannelHarness.ReadFrameAsync<WatchCatchUpProgressFrame>(pipe, token);
        Assert.IsTrue(readers.Single().IsClosed, "The first batch has already disposed its reader.");

        // Grow the MFT while the same volume handle is open. The old base record 9 now has its name
        // in a new extension, and the new base record 12 is also beyond the previous layout.
        records[9] = records[9] with
        {
            OmitFileName = true,
            AttributeList = true,
            AttributeListEntries = [(0x30, sequenceOne | 13)]
        };
        records[12] = new DumpRecord("new.txt", 5);
        records[13] = new DumpRecord("moved-leaf.txt", 6) { BaseReference = sequenceOne | 9 };
        using (var writer = File.OpenHandle(image.Path, access: FileAccess.Write, share: FileShare.ReadWrite))
        {
            RandomAccess.Write(writer, SyntheticNtfsImage.Build(MftDumpFixture.Build((int)DefaultRecordSize, 16, records)), 0);
        }

        var movedLeaf = new FileNameResolution(9, 1, FileNameLookupOutcome.Resolved, 6, "moved-leaf.txt");
        await idlePipe.SendAsync(UsnReadBuffers.Build(140, (sequenceOne | 9, 5, 121, hardLinkChange, "removed.txt")));
        await AssertSingleFileNameBatchAsync(pipe, 140, movedLeaf, token);
        await idlePipe.SendAsync(UsnReadBuffers.Build(150, (sequenceOne | 12, 5, 149, hardLinkChange, "removed.txt")));
        await AssertSingleFileNameBatchAsync(pipe, 150,
            new FileNameResolution(12, 1, FileNameLookupOutcome.Resolved, 5, "new.txt"), token);
        await HostChannelHarness.ReadFrameAsync<WatchCatchUpProgressFrame>(pipe, token);
        await HostChannelHarness.ReadFrameAsync<CaughtUpFrame>(pipe, token);

        // The tip query and journal enumerator own the first two synchronous opens.
        // The enumerator's overlapped handle comes from IdleUsnPipe through a separate hook.
        Assert.AreEqual(1, opened.Count - 2, "Catch-up lookup volume opens");
        Assert.IsTrue(opened.Last().IsClosed, "Catch-up releases its lookup volume before the next read.");
        Assert.HasCount(3, readers.Distinct(), "Each batch reads a fresh MFT layout.");

        await idlePipe.SendAsync(UsnReadBuffers.Build(170, (sequenceOne | 9, 5, 160, hardLinkChange, "removed.txt")));
        await AssertSingleFileNameBatchAsync(pipe, 170, movedLeaf, token);
        Assert.HasCount(4, opened, "A post-tip lookup opens its own volume.");
        Assert.IsTrue(opened.Last().IsClosed, "A post-tip lookup releases its volume with the batch.");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task ServeAsync_StartWatch_BatchCrossingTip_ReleasesHeldLookupAndOpensFreshVolume()
    {
        using var image = new TempFile();
        var records = MftDumpFixture.StandardRecords();
        SyntheticNtfsImage.Write(image.Path, MftDumpFixture.Build((int)DefaultRecordSize, 12, records));
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(DefaultRecordSize);
        var opened = new ConcurrentQueue<SafeFileHandle>();
        var heldClosedBeforeReopen = false;
        var imagePath = image.Path;
        FileUtilities.Hooks._getVolumeHandle = _ =>
        {
            if (opened.Count == 3)
            {
                heldClosedBeforeReopen = opened.Last().IsClosed;
            }

            var handle = File.OpenHandle(imagePath, share: FileShare.ReadWrite);
            opened.Enqueue(handle);
            return handle;
        };
        JournalQueryFake.Serve(journalIdentifier: 7, nextUsn: 150);
        using var idlePipe = await IdleUsnPipe.CreateAsync();
        const uint hardLinkChange = (uint)UsnReason.HardLinkChange;
        const ulong sequenceOne = 1UL << 48;
        QueuedUsnReads.Queue(UsnReadBuffers.Build(120, (sequenceOne | 7, 5, 101, hardLinkChange, "removed.txt")));
        var token = TestContext.CancellationToken;
        await using var harness = new HostChannelHarness(cancellationToken: token,
            host: JournalBrokerHost.CreateDefault(new FakeTimeProvider()));
        var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7, 100));

        await AssertSingleFileNameBatchAsync(pipe, 120,
            new FileNameResolution(7, 1, FileNameLookupOutcome.Resolved, 6, "Notes.txt"), token);
        await HostChannelHarness.ReadFrameAsync<WatchCatchUpProgressFrame>(pipe, token);
        var heldLookup = opened.Last();
        Assert.IsFalse(heldLookup.IsClosed, "The below-tip batch keeps its catch-up lookup open.");

        await idlePipe.SendAsync(UsnReadBuffers.Build(151, (sequenceOne | 9, 5, 150, hardLinkChange, "removed.txt")));
        await AssertSingleFileNameBatchAsync(pipe, 151,
            new FileNameResolution(9, 1, FileNameLookupOutcome.Resolved, 8, "leaf.txt"), token);
        await HostChannelHarness.ReadFrameAsync<WatchCatchUpProgressFrame>(pipe, token);
        await HostChannelHarness.ReadFrameAsync<CaughtUpFrame>(pipe, token);

        // Tip query, journal enumerator, one held below-tip lookup, and one fresh lookup for the crossing batch.
        Assert.AreEqual(2, opened.Count - 2, "The batch crossing the tip opens a fresh lookup volume.");
        Assert.IsTrue(heldClosedBeforeReopen, "The held catch-up lookup is closed before opening the crossing batch lookup.");
        Assert.IsTrue(heldLookup.IsClosed, "The held catch-up lookup is closed.");
        Assert.IsTrue(opened.Last().IsClosed, "The crossing batch releases its fresh lookup volume.");
    }

    static async Task AssertSingleFileNameBatchAsync(Stream pipe, long nextUsn, FileNameResolution expected,
        CancellationToken cancellationToken)
    {
        var batch = await HostChannelHarness.ReadFrameAsync<JournalBatchFrame>(pipe, cancellationToken);
        Assert.AreEqual(new UsnJournalCursor(7, nextUsn), batch.Cursor);
        Assert.HasCount(1, batch.Entries);
        Assert.AreEqual(expected, batch.FileNames.Single());
    }
}
