using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileIndexSharedRescanTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Rescan_TwoConcurrentCallsWhileIdle_ProduceOnce()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var held = await HoldStartAsync(watches, volume);
        var first = volume.RescanAsync(CancellationToken.None);
        var second = source.RescanAsync(CancellationToken.None);
        held.Gate.Release();
        await held.Start;

        var results = await Task.WhenAll(first, second);

        Assert.IsTrue(results.All(result => result.Outcome == RootOperationOutcome.Succeeded));
        Assert.AreEqual(2, fixture.ProductionCount);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public async Task Rescan_LateCallers_GetOneLaterProduction(int laterCallers)
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var gate = fixture.HoldProduction();
        var first = volume.RescanAsync(CancellationToken.None);
        await gate.Entered;
        var later = Enumerable.Range(0, laterCallers).Select(_ => source.RescanAsync(CancellationToken.None)).ToArray();
        gate.Release();

        var results = await Task.WhenAll(later.Append(first));

        Assert.IsTrue(results.All(result => result.Outcome == RootOperationOutcome.Succeeded));
        Assert.AreEqual(3, fixture.ProductionCount, "one running rescan and one pending production");
    }

    [TestMethod]
    public async Task Rescan_OneOfTwoCallersCancels_ProductionContinues()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        using var cancellation = new CancellationTokenSource();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var held = await HoldStartAsync(watches, volume);
        var first = volume.RescanAsync(cancellation.Token);
        var second = source.RescanAsync(CancellationToken.None);
        var production = fixture.HoldProduction();
        held.Gate.Release();
        await held.Start;
        try
        {
            await production.Entered;
            await cancellation.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
            Assert.IsFalse(fixture.LastProductionToken.IsCancellationRequested);
        }
        finally
        {
            production.Release();
        }
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await second).Outcome);
        Assert.AreEqual(2, fixture.ProductionCount);
    }

    [TestMethod]
    public async Task Rescan_EveryCallerCancels_CancelsTheProduction()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        using var cancellation = new CancellationTokenSource();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var original = volume.CurrentBlock;
        var held = await HoldStartAsync(watches, volume);
        var first = volume.RescanAsync(cancellation.Token);
        var second = source.RescanAsync(cancellation.Token);
        var production = fixture.HoldProduction();
        held.Gate.Release();
        await held.Start;
        try
        {
            await production.Entered;
            await cancellation.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => first);
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => second);
            Assert.IsTrue(fixture.LastProductionToken.IsCancellationRequested);
            Assert.AreSame(original, volume.CurrentBlock);
        }
        finally
        {
            production.Release();
        }
    }

    [TestMethod]
    public async Task Rescan_ViewDisposedWhileWaiting_EndsOnlyItsWait()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        var held = await HoldStartAsync(watches, volume);
        var first = volume.RescanAsync(CancellationToken.None);
        var second = source.RescanAsync(CancellationToken.None);
        var production = fixture.HoldProduction();
        held.Gate.Release();
        await held.Start;
        try
        {
            await production.Entered;
            await volume.DisposeAsync();
            var disposed = await first;
            Assert.IsInstanceOfType<OperationCanceledException>(disposed.Exception);
            Assert.IsFalse(fixture.LastProductionToken.IsCancellationRequested);
        }
        finally
        {
            production.Release();
        }
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await second).Outcome);
        Assert.AreEqual(2, fixture.ProductionCount);
    }

    [TestMethod]
    public async Task Rescan_SoleCallerDisposedBehindABlockedDisposalCallback_PreservesTheSiblingsSnapshot()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, CancellationToken.None));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None));
        Assert.AreEqual(RootOperationOutcome.Succeeded, (await source.StartWatchingAsync(CancellationToken.None)).Outcome);
        var original = source.CurrentBlock;
        var callback = new TestGate();
        // Both orders of callback execution reach a blocked callback before the rescan's own registration.
        await using var before = volume.DisposalToken.Register(Block);
        CancellationTokenRegistration after = default;
        Task? disposal = null;
        fixture.BeforeProduction = () =>
        {
            after = volume.DisposalToken.Register(Block);
            disposal = volume.DisposeAsync().AsTask();
            callback.Entered.Wait(CancellationToken.None);
        };
        RootOperationResult result;
        try
        {
            result = await volume.RescanAsync(CancellationToken.None);
        }
        finally
        {
            callback.Release();
        }

        await disposal!;
        await after.DisposeAsync();
        Assert.AreEqual(RootOperationOutcome.Failed, result.Outcome);
        Assert.IsInstanceOfType<OperationCanceledException>(result.Exception);
        Assert.AreSame(original, source.CurrentBlock, "a rescan whose only caller was disposed never publishes");
        Assert.HasCount(1, watches.Starts);
        Assert.AreEqual(0, watches.Watches.Single().DisposeCount);
        return;

        void Block()
        {
            callback.MarkEntered();
            callback.WaitForRelease(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task Rescan_FailedProduction_EveryCallerGetsTheSameFailure()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var held = await HoldStartAsync(watches, volume);
        fixture.BeforeProduction = () => throw new IOException("shared production failure");
        var first = volume.RescanAsync(CancellationToken.None);
        var second = source.RescanAsync(CancellationToken.None);
        held.Gate.Release();
        await held.Start;

        var results = await Task.WhenAll(first, second);

        Assert.AreEqual(RootOperationOutcome.Failed, results[0].Outcome);
        Assert.AreSame(results[0].Exception, results[1].Exception);
        Assert.AreEqual(2, fixture.ProductionCount);
    }

    [TestMethod]
    [DataRow(1, false)]
    [DataRow(3, true)]
    public async Task CheckpointLoss_IsReportedOnBothViews(int lossCount, bool stopped)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        await volume.StartWatchingAsync(CancellationToken.None);
        await source.StartWatchingAsync(CancellationToken.None);
        var losses = new Queue<JournalCheckpointLoss?>(Enumerable.Repeat<JournalCheckpointLoss?>(
            CatchUpLossTestSupport.StandardCatchUpLoss('T'), lossCount).Append(null));
        fixture.CatchUpLoss = losses.Dequeue;
        var firstFaults = new List<WatchFault>();
        var secondFaults = new List<WatchFault>();
        volume.WatchFaulted += firstFaults.Add;
        source.WatchFaulted += secondFaults.Add;

        await volume.RescanAsync(CancellationToken.None);

        Assert.AreEqual(volume.Status.Watch.CheckpointLoss, source.Status.Watch.CheckpointLoss);
        Assert.AreEqual(JournalCheckpointLossDetection.ScanCatchUp, source.Status.Watch.CheckpointLoss!.DetectedDuring);
        Assert.AreEqual(stopped, source.Status.Watch.IsRecoveryStopped);
        Assert.AreEqual(volume.Status.Watch.ConsecutiveLostCatchUps, source.Status.Watch.ConsecutiveLostCatchUps);
        Assert.HasCount(lossCount, firstFaults);
        Assert.HasCount(lossCount, secondFaults);
    }

    [TestMethod]
    public async Task Generation_IsOneValuePerBlock()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var initial = volume.Status.Block!.Generation;

        await SharedScanFixture.ApplyAsync(source, SharedScanFixture.Record(31, 30, "a.txt", UsnReason.DataOverwrite));
        var changed = source.Status.Block!.Generation;
        Assert.IsGreaterThan(initial, changed);
        Assert.AreEqual(changed, volume.Status.Block.Generation);
        await volume.RescanAsync(CancellationToken.None);

        Assert.IsGreaterThan(changed, volume.Status.Block.Generation);
        Assert.AreEqual(volume.Status.Block.Generation, source.Status.Block!.Generation);
    }

    [TestMethod]
    public async Task Rescan_ViewMarkedDisposedBeforeAdmission_ThrowsOperationCanceledWithoutProduction_Issue1557()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        var options = fixture.Options(RootKey.FromDirectory(fixture.SourcePath));
        var resolved = RootResolution.Resolve(RootKind.PrepareOpenOptions(options));
        var cacheDirectoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fixture.CacheDirectoryPath));
        var key = VolumeScanKey.For(resolved, options, cacheDirectoryPath)!.Value;
        var scan = fixture.Registry.Attach(key, _ => throw new InvalidOperationException("must reuse live scan"));
        try
        {
            var disposedView = new FileIndex.IndexView(source, resolved) { Scan = scan };
            lock (scan.StateLock)
            {
                disposedView.MarkDisposedLocked();
            }

            var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
                () => scan.RescanAsync(disposedView, TestContext.CancellationToken));

            Assert.AreEqual(source.DisposalToken, cancelled.CancellationToken);
            Assert.AreEqual(1, fixture.ProductionCount, "a disposed view queues no rescan production");
        }
        finally
        {
            fixture.Registry.Detach(key, scan);
        }
    }

    static async Task<(TestGate Gate, Task<RootOperationResult> Start)> HoldStartAsync(ScriptedWatchSource watches, FileIndex index)
    {
        var gate = new TestGate();
        watches.HoldStart(gate);
        var start = index.StartWatchingAsync(CancellationToken.None);
        await gate.Entered;
        return (gate, start);
    }
}
