using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessTests
{
    [TestMethod]
    public async Task ScanVolumeAsync_ScanReady_ReleasesThatVolumesSectionWhileAnUnreadVolumeStaysLive()
    {
        var armedC = new UsnJournalCursor(7, 100);
        var armedD = new UsnJournalCursor(8, 200);
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);

        var scanC = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(), null, CancellationToken.None);
        var (pipeC, _) = await broker.AcceptScanAsync(Volume);
        var channelC = pipeC;
        var sectionC = broker.Sections.ForVolume('C');
        broker.WriteSection(sectionC.SectionName, armedC);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channelC, frame: new CursorFrame(armedC));
        await WriteReadyAsync(channelC);
        await sectionC.Lifetime.Disposed.WaitAsync(TestContext.CancellationToken);

        // C's section is released after its ScanReady while its scan still waits for catch-up.
        var scanD = broker.Process.ScanVolumeAsync(TestBlockSections.Target() with { Volume = 'D' }, new MftScanOptions(), null, CancellationToken.None);
        var (pipeD, _) = await broker.AcceptScanAsync(Volume);
        var channelD = pipeD;
        var sectionD = broker.Sections.ForVolume('D');

        Assert.AreEqual(1, sectionC.Lifetime.DisposeCount, "Volume C's section must be released once its ScanReady is consumed");
        Assert.AreEqual(0, sectionD.Lifetime.DisposeCount, "Volume D's section must stay live while its scan is unread");
        Assert.IsFalse(scanC.IsCompleted);

        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channelC, frame: new ScanCompletedFrame());
        await channelC.DisposeAsync();
        var resultC = await scanC.WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(0, sectionD.Lifetime.DisposeCount, "Volume C completing must not release volume D's section");

        broker.WriteSection(sectionD.SectionName, armedD);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channelD, frame: new CursorFrame(armedD));
        await WriteReadyAsync(channelD);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channelD, frame: new ScanCompletedFrame());
        await channelD.DisposeAsync();
        var resultD = await scanD.WaitAsync(TestContext.CancellationToken);
        using var blockC = resultC.Block;
        using var blockD = resultD.Block;

        Assert.AreEqual(1, sectionC.Lifetime.DisposeCount);
        Assert.AreEqual(1, sectionD.Lifetime.DisposeCount);
        Assert.AreEqual(armedC, resultC.ArmedCursor);
        Assert.IsNull(resultC.CatchUpLoss);
        Assert.AreEqual(armedD, resultD.ArmedCursor);
        Assert.IsNull(resultD.CatchUpLoss);
        Assert.AreSame(sectionC.Block, blockC);
        Assert.AreSame(sectionD.Block, blockD);
    }

    [TestMethod]
    public async Task ScanVolumeAsync_LinkBatch_FinalizesRowsPostingsAndReopen()
    {
        var target = TestBlockSections.Target() with { DeleteOnClose = false };
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(target, new MftScanOptions(), null, CancellationToken.None);
        var (pipe, _) = await broker.AcceptScanAsync(Volume);
        await using (var channel = pipe)
        {
            broker.WriteSection(broker.Sections.Single().SectionName, Armed);
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel,
                frame: new CursorFrame(Armed));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel,
                frame: new LinkCapacityFrame(LinkLayout.PlanScanCapacity(1, 131072)));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel,
                frame: new LinkBatchFrame([new MftScannedLink(20, 1, 5)], ["alias.txt"]));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel,
                frame: new ScanReadyFrame(0));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel,
                frame: new ScanCompletedFrame());
        }
        var result = await scan.WaitAsync(TestContext.CancellationToken);
        var block = result.Block;

        Assert.AreEqual(1u, block.LinkRowCount);
        Assert.AreEqual(LinkLayout.PlanScanCapacity(1, block.SlotCapacity), block.LinkCapacity);
        Assert.AreEqual("alias.txt", NamePool.ReadRowName(block, LinkLayout.FirstRowIndex).ToString());
        Assert.AreEqual(3u, block.Header.LiveRowCount);
        Assert.AreEqual(1u, block.Header.LiveFileCount);
        Assert.IsTrue(block.Header.IsComplete);
        Assert.IsNull(PostingIntegrity.Check(block));
        var writer = new BlockWriter(block);
        Assert.IsTrue(writer.TryFindFileRow(20, 5, "alias.txt", out _));
        block.Dispose();

        using var reopened = BlockFile.Open(target.Store, target.BlockPath, target.VolumeSerial, out var validation);
        Assert.IsNull(validation);
        Assert.IsNotNull(reopened);
        Assert.AreEqual(1u, reopened.LinkRowCount);
        Assert.IsNull(PostingIntegrity.Check(reopened));
    }

    [TestMethod]
    public async Task ScanVolumeAsync_ChannelLossAfterLinkBatch_DiscardsResizedCandidate()
    {
        var target = TestBlockSections.Target();
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(target, new MftScanOptions(), null, CancellationToken.None);
        var (pipe, _) = await broker.AcceptScanAsync(Volume);
        var section = broker.Sections.Single();
        broker.WriteSection(section.SectionName, Armed);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
            frame: new CursorFrame(Armed));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
            frame: new LinkCapacityFrame(LinkLayout.PlanScanCapacity(1, 131072)));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
            frame: new LinkBatchFrame([new MftScannedLink(20, 1, 5)], ["alias.txt"]));
        await pipe.DisposeAsync();

        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        BlockFileAssertions.IsDisposed(section.Block);
        Assert.IsFalse(target.Store.Exists(target.BlockPath));
    }

    [TestMethod]
    public async Task ScanVolumeAsync_ErrorFrame_DisposesSectionLifetimeImmediately()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ScanVolume = (_, _, _, _, _, _) =>
                throw new IOException("volume failed")
        }));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(), null, CancellationToken.None).WaitAsync(TestContext.CancellationToken));

        var section = broker.Sections.Single();
        Assert.AreEqual("volume failed", exception.Message);
        Assert.AreEqual(1, section.Lifetime.DisposeCount, "an Error frame must immediately release the failed volume's section");
        BlockFileAssertions.IsDisposed(section.Block);
    }

    [TestMethod]
    public async Task ScanVolumeAsync_ScanProgressFrames_ReachTheOptionsProgressCallback()
    {
        var reports = new List<BlockWriteProgress>();
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            new SynchronousProgress<BlockWriteProgress>(reports.Add), CancellationToken.None);

        var (pipe, _) = await broker.AcceptScanAsync(Volume);
        var channel = pipe;
        broker.WriteSection(broker.Sections.Single().SectionName, Armed);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel, frame: new CursorFrame(Armed));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel, frame: new ScanProgressFrame(
            BlockWriteProgress.Scanning(50, 100)));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel, frame: new ScanProgressFrame(
            BlockWriteProgress.Scanning(100, 100)));
        await WriteReadyAsync(channel);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel, frame: new ScanCompletedFrame());
        await channel.DisposeAsync();
        var result = await scan.WaitAsync(TestContext.CancellationToken);
        result.Block.Dispose();

        Assert.HasCount(3, reports);
        Assert.AreEqual(50, reports[0].RecordsProcessed);
        Assert.AreEqual(100, reports[1].RecordsProcessed);
        Assert.IsTrue(reports.Take(2).All(report => report.TotalRecords == 100 && report.Phase == BlockScanPhase.Scanning));
        Assert.AreEqual(BlockScanPhase.Indexing, reports[2].Phase);
    }

    [TestMethod]
    public async Task ScanVolumeAsync_ScanProgressFrame_DoesNotCompleteTheScan()
    {
        var progressReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new List<BlockWriteProgress>();
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            new SynchronousProgress<BlockWriteProgress>(report =>
            {
                reports.Add(report);
                progressReceived.TrySetResult();
            }), CancellationToken.None);

        var (pipe, _) = await broker.AcceptScanAsync(Volume);
        var channel = pipe;
        var section = broker.Sections.Single();
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel, frame: new CursorFrame(Armed));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel, frame: new ScanProgressFrame(
            BlockWriteProgress.Scanning(10, 100)));
        await progressReceived.Task.WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(scan.IsCompleted, "a ScanProgress frame must not complete the volume");
        Assert.AreEqual(0, section.Lifetime.DisposeCount, "the section is released by ScanReady, not by progress");

        broker.WriteSection(section.SectionName, Armed);
        await WriteReadyAsync(channel);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: channel, frame: new ScanCompletedFrame());
        await channel.DisposeAsync();
        var result = await scan.WaitAsync(TestContext.CancellationToken);
        result.Block.Dispose();

        Assert.HasCount(2, reports);
        Assert.AreEqual(10, reports[0].RecordsProcessed);
        Assert.AreEqual(BlockScanPhase.Indexing, reports[1].Phase);
        Assert.AreEqual(Armed, result.ArmedCursor);
        Assert.IsNull(result.CatchUpLoss);
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
    }

    [TestMethod]
    public async Task ScanVolume_LifetimeDisposeThrowingAfterScanReady_IsNotRetriedAndBlockIsReleased()
    {
        var sections = new ThrowingLifetimeSections();
        var writer = new RecordingBlockSectionWriter(new FakeTimeProvider(), sections.Inner.Resolve);
        // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to InProcessBrokerHandle on Start
        var resources = new ScriptedBrokerResources(sections.Inner, writer, sections.Create);
        await using var handle = BrokerTestHarness.Start(BrokerHostFactory.Create(), resources,
            new BrokerTestHarnessOptions { TimeProvider = new FakeTimeProvider() }, null, null);

        var exception = await Assert.ThrowsExactlyAsync<IOException>(() => handle.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(), null, CancellationToken.None).WaitAsync(TestContext.CancellationToken));

        Assert.AreEqual("release failed", exception.Message);
        Assert.AreEqual(1, sections.Lifetime.DisposeCount, "the catch must not dispose a lifetime whose release already ran");
        BlockFileAssertions.IsDisposed(sections.Inner.Single().Block);
    }

    sealed class ThrowingLifetimeSections
    {
        public TestBlockSections Inner { get; } = new();

        public ThrowingLifetime Lifetime { get; } = new();

        public (string SectionName, BlockFile Block, IDisposable Lifetime) Create(VolumeKey volume,
            BlockFileCreateOptions options)
        {
            var (sectionName, block, _) = Inner.Create(volume, options);
            return (sectionName, block, Lifetime);
        }
    }

    sealed class ThrowingLifetime : IDisposable
    {
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            throw new IOException("release failed");
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
