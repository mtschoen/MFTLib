using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public class BrokerMftBlockProducerProtocolTests : BrokerBlockTestBase
{
    [TestMethod]
    [DataRow((long)uint.MaxValue)]
    [DataRow((long)uint.MaxValue + 1)]
    [DataRow(long.MaxValue)]
    public async Task Produce_SaturatesSkippedRecordCount(long skippedRecordCount)
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var resultTask = ProduceAsync(broker.Process, Target());

        await SendCompleteScanAsync(broker, skippedRecordCount);
        var result = await resultTask.WaitAsync(TestContext.CancellationToken);
        result.Block.Dispose();

        Assert.AreEqual(uint.MaxValue, result.SkippedRecordCount);
    }

    [TestMethod]
    public async Task Scan_SendsBlockSpecificationAndPlansFromVolumeQuery()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var request = Target();
        var resultTask = ProduceAsync(broker.Process, request);

        var (pipe, order) = await broker.AcceptScanAsync(VolumeInformation);
        var section = broker.Sections.Single();

        Assert.AreEqual(BrokerFrameKind.ArmAndScan, order.Kind);
        Assert.AreEqual(section.SectionName, order.RequireSectionName('C'));
        var expected = MftBlockCapacity.Plan(VolumeInformation, default);
        Assert.AreEqual(expected.SlotCapacity, section.Block.Header.SlotCapacity);
        Assert.AreEqual(expected.NamePoolCapacity, section.Block.Header.NamePoolCapacity);
        Assert.AreEqual(request.BlockPath, section.Block.Path);

        await CompleteScanAsync(broker, pipe, section.SectionName, 0);
        await pipe.DisposeAsync();
        var result = await resultTask.WaitAsync(TestContext.CancellationToken);
        using var block = result.Block;

        Assert.AreSame(section.Block, block);
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
    }

    [TestMethod]
    public async Task Produce_LinkBatchNameRefusal_DoesNotReportIndexingForDiscardedAttempt()
    {
        var reports = new List<IndexScanProgress>();
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var request = Target() with { Progress = new SynchronousProgress<IndexScanProgress>(reports.Add) };
        var progress = MftBlockProgressAdapter.Create(request);
        string[] names = [.. Enumerable.Range(0, 8000).Select(index => new string('λ', 247) + index.ToString("D8", System.Globalization.CultureInfo.InvariantCulture))];

        var discardedTask = broker.Process.ScanVolumeAsync(request, new MftScanOptions(), progress, CancellationToken.None);
        var (firstPipe, _) = await broker.AcceptScanAsync(VolumeInformation);
        await using (firstPipe)
        {
            broker.WriteSection(broker.Sections.Single().SectionName, ArmedCursor);
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: firstPipe,
                frame: new CursorFrame(ArmedCursor));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: firstPipe,
                frame: new LinkCapacityFrame(LinkLayout.PlanScanCapacity(8000, 165536)));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: firstPipe,
                frame: new LinkBatchFrame([.. names.Select(_ => new MftScannedLink(20, 1, 5))], names));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: firstPipe,
                frame: new LinkBatchFrame([new MftScannedLink(20, 1, 5)], ["trailing-link"]));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: firstPipe,
                frame: new ScanProgressFrame(BlockWriteProgress.Indexing));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: firstPipe,
                frame: new ScanReadyFrame(0));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: firstPipe,
                frame: new ScanCompletedFrame());
        }

        var discarded = await discardedTask.WaitAsync(TestContext.CancellationToken);
        using (discarded.Block)
        {
            Assert.IsTrue(discarded.Block.Header.IsCapacityExhausted,
                $"used={discarded.Block.NamePoolUsed} capacity={discarded.Block.NamePoolCapacity} flags={discarded.Block.Header.Flags}");
            Assert.IsFalse(new BlockWriter(discarded.Block).TryFindFileRow(20, 5, "trailing-link", out _));
        }

        var successfulTask = broker.Process.ScanVolumeAsync(request, new MftScanOptions(), progress, CancellationToken.None);
        var (secondPipe, secondOrder) = await broker.AcceptScanAsync(VolumeInformation);
        await using (secondPipe)
        {
            broker.WriteSection(secondOrder.SectionName, ArmedCursor);
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: secondPipe,
                frame: new CursorFrame(ArmedCursor));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: secondPipe,
                frame: new LinkCapacityFrame(0));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: secondPipe,
                frame: new ScanProgressFrame(BlockWriteProgress.Indexing));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: secondPipe,
                frame: new ScanReadyFrame(0));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: secondPipe,
                frame: new ScanCompletedFrame());
        }

        var result = await successfulTask.WaitAsync(TestContext.CancellationToken);
        using var block = result.Block;
        Assert.IsFalse(block.Header.IsCapacityExhausted);
        Assert.AreEqual(1, reports.Count(sample => sample.Phase == IndexScanPhase.Indexing));
        Assert.HasCount(2, broker.Sections.All());
    }

    [TestMethod]
    [DataRow(false, typeof(InvalidOperationException), "more links than its capacity frame planned")]
    [DataRow(true, typeof(InvalidDataException), "base-row cursors do not fit")]
    public async Task Produce_InconsistentBrokerLinkPlan_RejectsAndDeletesTheBlock(
        bool invalidRows, Type exceptionType, string expectedMessage)
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var request = Target();
        var pending = ProduceAsync(broker.Process, request);
        var (pipe, order) = await broker.AcceptScanAsync(VolumeInformation);
        var section = broker.Sections.Single();
        await using (pipe)
        {
            broker.WriteSection(order.SectionName, ArmedCursor);
            if (invalidRows)
            {
                section.Block.Header.RowCount = section.Block.Header.SlotCapacity + 1;
            }

            var token = TestContext.CancellationToken;
            await HostChannelHarness.WriteFrameAsync(cancellationToken: token, stream: pipe, frame: new CursorFrame(ArmedCursor));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: token, stream: pipe,
                frame: new ScanProgressFrame(new BlockWriteProgress(BlockScanPhase.Scanning, 1, 1)));
            await HostChannelHarness.WriteFrameAsync(cancellationToken: token, stream: pipe, frame: new LinkCapacityFrame(0));
            if (!invalidRows)
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: token, stream: pipe,
                    frame: new LinkBatchFrame([new MftScannedLink(20, 1, 5)], ["unplanned-link"]));
            }
        }

        var failure = await Assert.ThrowsAsync<Exception>(
            () => pending.WaitAsync(TestContext.CancellationToken));

        Assert.AreEqual(exceptionType, failure.GetType());
        Assert.Contains(expectedMessage, failure.Message);
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        BlockFileAssertions.IsDisposed(section.Block);
        Assert.IsFalse(request.Store.Exists(request.BlockPath));
    }

    [TestMethod]
    public async Task Scan_VolumeQueryFailure_FailsBeforeCreatingBlock()
    {
        // The block is sized from the volume query, so a refused query fails the scan before any
        // section exists (BrokerProcess.Scan.cs: ScanDriveAsync awaits QueryVolumeAsync first).
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var request = Target();
        var resultTask = ProduceAsync(broker.Process, request);

        var query = await broker.ReadRequestAsync<QueryVolumeFrame>();
        await broker.WriteControlAsync(new ErrorFrame(query.RequestId, "query failed"));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => resultTask.WaitAsync(TestContext.CancellationToken));

        Assert.AreEqual("query failed", exception.Message);
        Assert.IsEmpty(broker.Sections.All());
        Assert.IsFalse(request.Store.Exists(request.BlockPath));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Produce_DisconnectionDisposesBlockBeforeReturning(bool sendReady)
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var request = Target();
        var resultTask = ProduceAsync(broker.Process, request);

        var (pipe, _) = await broker.AcceptScanAsync(VolumeInformation);
        await using (pipe)
        {
            if (sendReady)
            {
                broker.WriteSection(broker.Sections.Single().SectionName, ArmedCursor);
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new CursorFrame(ArmedCursor));
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new LinkCapacityFrame(0));
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ScanReadyFrame(0));
            }
        }

        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => resultTask.WaitAsync(TestContext.CancellationToken));
        var section = broker.Sections.Single();
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        BlockFileAssertions.IsDisposed(section.Block);
        Assert.IsFalse(request.Store.Exists(request.BlockPath));
    }

    [TestMethod]
    [DataRow("MissingReady", "ScanProgress, LinkCapacity, LinkBatch or ScanReady")]
    [DataRow("MissingCursor", "Cursor")]
    [DataRow("RepeatedReady", "ScanCompleted or CatchUpLost")]
    [DataRow("ErrorAfterReady", "scan failed after ready")]
    public async Task Produce_RejectsBrokenExchangeAndDisposesBlock(string fault, string message)
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var resultTask = ProduceAsync(broker.Process, Target());

        var (pipe, _) = await broker.AcceptScanAsync(VolumeInformation);
        await using (pipe)
        {
            broker.WriteSection(broker.Sections.Single().SectionName, ArmedCursor);
            if (fault != "MissingCursor")
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new CursorFrame(ArmedCursor));
            }

            if (fault == "MissingReady")
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ScanCompletedFrame());
            }
            else
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new LinkCapacityFrame(0));
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ScanReadyFrame(0));
            }

            if (fault == "RepeatedReady")
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ScanReadyFrame(0));
            }
            else if (fault == "ErrorAfterReady")
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
                    frame: new ErrorFrame(0, "scan failed after ready"));
            }
        }

        Exception exception;
        if (fault == "ErrorAfterReady")
        {
            exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => resultTask.WaitAsync(TestContext.CancellationToken));
        }
        else
        {
            exception = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => resultTask.WaitAsync(TestContext.CancellationToken));
        }

        Assert.Contains(message, exception.Message);
        var section = broker.Sections.Single();
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        BlockFileAssertions.IsDisposed(section.Block);
    }

    async Task SendCompleteScanAsync(ScriptedBroker broker, long skippedRecordCount)
    {
        var (pipe, _) = await broker.AcceptScanAsync(VolumeInformation);
        await using var channel = pipe;
        await CompleteScanAsync(broker, channel, broker.Sections.Single().SectionName, skippedRecordCount);
    }

    async Task CompleteScanAsync(ScriptedBroker broker, Stream pipe, string sectionName, long skippedRecordCount)
    {
        broker.WriteSection(sectionName, ArmedCursor);
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new CursorFrame(ArmedCursor));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new LinkCapacityFrame(0));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ScanReadyFrame(skippedRecordCount));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ScanCompletedFrame());
    }

    public TestContext TestContext { get; set; } = null!;
}
