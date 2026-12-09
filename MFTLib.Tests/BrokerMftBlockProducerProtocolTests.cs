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
    public async Task Scan_VolumeQueryFailure_FailsBeforeCreatingBlock()
    {
        // The block is sized from the volume query, so a refused query fails the scan before any
        // section exists (BrokerProcess.Scan.cs: ScanDriveAsync awaits QueryVolumeAsync first).
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var request = Target();
        var resultTask = ProduceAsync(broker.Process, request);

        var query = await broker.ReadRequestAsync();
        Assert.AreEqual(BrokerFrameKind.QueryVolume, query.Kind);
        await broker.WriteControlAsync(BrokerFrame.Error(query.RequestId, "query failed"));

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
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(ArmedCursor));
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(0));
            }
        }

        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => resultTask.WaitAsync(TestContext.CancellationToken));
        var section = broker.Sections.Single();
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        BlockFileAssertions.IsDisposed(section.Block);
        Assert.IsFalse(request.Store.Exists(request.BlockPath));
    }

    [TestMethod]
    [DataRow("MissingReady", "ScanProgress or ScanReady")]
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
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(ArmedCursor));
            }

            if (fault == "MissingReady")
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanCompleted());
            }
            else
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(0));
            }

            if (fault == "RepeatedReady")
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(0));
            }
            else if (fault == "ErrorAfterReady")
            {
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe,
                    frame: BrokerFrame.Error(0, "scan failed after ready"));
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
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ArmedCursor(ArmedCursor));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanReady(skippedRecordCount));
        await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: BrokerFrame.ScanCompleted());
    }

    public TestContext TestContext { get; set; } = null!;
}
