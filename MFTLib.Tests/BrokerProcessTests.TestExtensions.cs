using System.IO.Pipelines;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessTests
{
    sealed class UnavailableHostClock(Exception failure) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw failure;
    }

    sealed class DisposeBeforeWriteStream(Stream inner, Action onWrite) : DelegatingStream(inner)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onWrite();
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    static SyntheticJournalCursor ArmedSynthetic => Armed.ToSynthetic();

    static SyntheticScanRecord SyntheticRecord(ulong recordNumber, string name, ushort flags = 1) =>
        new()
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = 5,
            FileName = name,
            InUse = (flags & 1) != 0,
            IsDirectory = (flags & 2) != 0
        };

    static ScriptedBrokerVolumes ScriptedVolumes(
        Func<ScriptedScan, IEnumerable<IReadOnlyList<SyntheticScanRecord>>>? scanVolume = null) => new()
        {
            QueryJournalCursor = _ => ArmedSynthetic,
            ScanVolume = scanVolume
        };

    public enum HandleDisposalEdge
    {
        Sequential,
        OverlappingHandle,
        ProcessFirst
    }

    static IEnumerable<IReadOnlyList<SyntheticScanRecord>> BatchesWithHeldCleanup(TestGate scanStarted,
        TestGate cleanupGate, CancellationToken cancellationToken, CancellationToken testToken)
    {
        scanStarted.MarkEntered();
        try
        {
            cancellationToken.WaitHandle.WaitOne();
        }
        finally
        {
            cleanupGate.MarkEntered();
            cleanupGate.WaitForRelease(testToken);
        }

        yield break;
    }

    [TestMethod]
    [DataRow(HandleDisposalEdge.Sequential)]
    [DataRow(HandleDisposalEdge.OverlappingHandle)]
    [DataRow(HandleDisposalEdge.ProcessFirst)]
    public async Task ScriptedVolumes_AnswerTheDefaultSmallVolumeAndDisposeTwice(HandleDisposalEdge edge)
    {
        if (edge == HandleDisposalEdge.Sequential)
        {
            var handle = BrokerTestHarness.StartInProcess(ScriptedVolumes(), new FakeTimeProvider());
            var process = handle.Process;
            try
            {
                var volume = await process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken);
                Assert.AreEqual(256 * 1024, volume.MftValidDataLength);
                Assert.AreEqual(1024u, volume.BytesPerFileRecordSegment);
                Assert.AreEqual(256, volume.MftRecordCount);
                await handle.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
                await process.Ended.WaitAsync(TestContext.CancellationToken);
            }
            finally
            {
                await handle.DisposeAsync();
            }

            return;
        }

        var scanStarted = new TestGate();
        var cleanupGate = new TestGate();
        var handleWithScan = BrokerTestHarness.StartInProcess(ScriptedVolumes(scan =>
            BatchesWithHeldCleanup(scanStarted, cleanupGate, scan.CancellationToken, TestContext.CancellationToken)), new FakeTimeProvider());
        var activeProcess = handleWithScan.Process;
        try
        {
            var scanTask = activeProcess.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
                null, CancellationToken.None);
            await scanStarted.Entered.WaitAsync(TestContext.CancellationToken);

            var scan = handleWithScan.Scans.Single();
            Assert.AreEqual(new VolumeKey('C'), scan.Volume);

            var first = edge == HandleDisposalEdge.ProcessFirst
                ? activeProcess.DisposeAsync().AsTask()
                : handleWithScan.DisposeAsync().AsTask();
            await cleanupGate.Entered.WaitAsync(TestContext.CancellationToken);

            var second = handleWithScan.DisposeAsync().AsTask();
            Assert.IsFalse(first.IsCompleted);
            Assert.IsFalse(second.IsCompleted);

            cleanupGate.Release();
            await first.WaitAsync(TestContext.CancellationToken);
            await second.WaitAsync(TestContext.CancellationToken);
            await activeProcess.Ended.WaitAsync(TestContext.CancellationToken);
            await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scanTask);
        }
        finally
        {
            cleanupGate.Release();
            await handleWithScan.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ScriptedVolumes_QueryVolumeOverridesTheDefault()
    {
        await using var handle = BrokerTestHarness.StartInProcess(ScriptedVolumes() with { QueryVolume = _ => Volume }, new FakeTimeProvider());
        await using var other = BrokerTestHarness.StartInProcess(ScriptedVolumes(), new FakeTimeProvider());
        using var cancellation = new CancellationTokenSource();
        handle.Process.Hooks.AfterControlWriteLockAcquired = cancellation.Cancel;
        await AssertCancelledAsync(handle.Process.QueryVolumeAsync('C', cancellation.Token));
        Assert.AreEqual(0, handle.Process.Hooks.PendingRequestCount);
        using var independentCancellation = new CancellationTokenSource();
        handle.Process.Hooks.AfterControlWriteLockAcquired = independentCancellation.Cancel;
        var independent = await other.Process.QueryVolumeAsync('D', independentCancellation.Token).WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(256L, independent.MftRecordCount);
        handle.Process.Hooks.AfterControlWriteLockAcquired = null;
        var volume = await handle.Process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        Assert.AreEqual(Volume.MftRecordCount, volume.MftRecordCount);
    }

    [TestMethod]
    public void ScriptedVolumes_RejectNullVolumesBeforeStarting()
    {
        var failure = Assert.ThrowsExactly<ArgumentNullException>(() => BrokerTestHarness.StartInProcess(null!, new FakeTimeProvider()));

        Assert.AreEqual("volumes", failure.ParamName);
    }

    [TestMethod]
    public void ScriptedVolumes_RejectANullClockBeforeStarting()
    {
        var failure = Assert.ThrowsExactly<ArgumentNullException>(() =>
            BrokerTestHarness.StartInProcess(ScriptedVolumes(), null!));

        Assert.AreEqual("timeProvider", failure.ParamName);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task HostStartupFailure_EndsProcessAndDisposalDoesNotThrow(bool cancelled)
    {
        Exception failure = cancelled ? new OperationCanceledException("host cancelled")
            : new InvalidOperationException("host unavailable");
        // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to InProcessBrokerHandle on Start
        var resources = ScriptedBrokerResources.Create(new FakeTimeProvider());
        var handle = BrokerTestHarness.Start(
            BrokerHostFactory.Create(new() { TimeProvider = new UnavailableHostClock(failure) }), resources,
            new BrokerTestHarnessOptions { TimeProvider = new FakeTimeProvider() }, null, null);
        var process = handle.Process;
        try
        {
            Assert.IsEmpty(handle.Scans, "Host startup failed before any scan began.");
            await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
                process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken));
            await process.DisposeAsync().AsTask().WaitAsync(TestContext.CancellationToken);
            await process.Ended.WaitAsync(TestContext.CancellationToken);
        }
        finally
        {
            await handle.DisposeAsync();
        }

        BlockFileAssertions.IsDisposed(resources.Writer.Block);
    }

    [TestMethod]
    public async Task ControlWriterCompletedDuringRequest_ThrowsBrokerChannelLostException()
    {
        var clientToHost = new Pipe();
        var hostToClient = new Pipe();
        Action[] closeClient = [null!];
        await using var writeWrapper = new DisposeBeforeWriteStream(
            clientToHost.Writer.AsStream(), () => closeClient[0]());
        await using var clientControl = new InMemoryDuplexStream(hostToClient.Reader.AsStream(), writeWrapper);
        closeClient[0] = clientControl.Dispose;
        await using var hostControl = new InMemoryDuplexStream(
            clientToHost.Reader.AsStream(), hostToClient.Writer.AsStream());
        var pipes = new InMemoryBrokerPipes(new BrokerTestHarnessOptions { TimeProvider = new FakeTimeProvider() }, null);
        await using var process = new BrokerProcess(
            clientControl, pipes, NoScanBlockSections.Factory, new FakeTimeProvider());

        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken));
        await process.Ended.WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task Crash_EndsTheClientAsABrokerDeathDoes()
    {
        await using var handle = BrokerTestHarness.StartInProcess(ScriptedVolumes(), new FakeTimeProvider());
        var process = handle.Process;
        await process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        handle.Crash();
        handle.Crash();

        var reason = await process.Ended.WaitAsync(TestContext.CancellationToken);
        Assert.AreNotEqual("The broker process was disposed.", reason);
        Assert.IsTrue(process.Ended.IsCompleted);
        await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() =>
            process.QueryVolumeAsync('C', CancellationToken.None).WaitAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task ScriptedVolumes_WithoutScanVolumeRefuseAScanWithAClearError()
    {
        var target = TestBlockSections.Target(volumeSerial: 1);
        await using var handle = BrokerTestHarness.StartInProcess(ScriptedVolumes(), new FakeTimeProvider());

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            handle.Process.ScanVolumeAsync(target, new MftScanOptions(), null, CancellationToken.None)
                .WaitAsync(TestContext.CancellationToken));

        Assert.Contains("no scan source", failure.Message);
        Assert.AreEqual(new VolumeKey('C'), handle.Scans.Single().Volume);
    }
}
