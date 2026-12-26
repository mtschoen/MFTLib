using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Withdrawing the last watch request while an automatic recovery is scanning supersedes that recovery and
///     returns without waiting for its scan, as a stop does. Only the last detach cancels and drains it. The
///     recovery's production is held for the whole withdrawal; no clock.
/// </summary>
[TestClass]
public sealed class FileIndexWatchWithdrawalDuringRecoveryTests
{
    public TestContext TestContext { get; set; } = null!;
    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [DataRow("dispose")]
    [DataRow("cancel")]
    public async Task LastRequestWithdrawn_WhileARecoveryScans_ReturnsBeforeTheScanEnds(string mode)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, Token));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token));
        var production = await BeginRecoveryAsync(fixture, watches, volume);
        var recovery = RecoveryOf(volume);

        try
        {
            if (mode == "dispose")
            {
                await volume.DisposeAsync().AsTask().WaitAsync(Token);
            }
            else
            {
                // The second view's first start waits behind the recovery and becomes the last request.
                using var cancellation = new CancellationTokenSource();
                var pending = source.StartWatchingAsync(cancellation.Token);
                _ = await volume.StopWatchingAsync(Token).WaitAsync(Token);
                Assert.IsFalse(pending.IsCompleted);
                await cancellation.CancelAsync();
                var cancelled = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => pending.WaitAsync(Token));
                Assert.AreEqual(cancellation.Token, cancelled.CancellationToken);
            }

            Assert.IsFalse(recovery.IsCompleted, "the withdrawal returned while the recovery's scan was still held");
            Assert.IsFalse(fixture.LastProductionToken.IsCancellationRequested);
            Assert.AreEqual(WatchState.NotStarted, source.Status.Watch.State);
        }
        finally
        {
            production.Release();
        }

        await recovery.WaitAsync(Token);

        Assert.AreEqual(WatchState.NotStarted, source.Status.Watch.State);
        Assert.AreEqual(RootState.Ready, source.Status.State);
        Assert.HasCount(1, watches.Starts, "the superseded recovery restarted no watch");
    }

    [TestMethod]
    public async Task LastDetach_AfterAWithdrawalLeftARecoveryScanning_CancelsAndDrainsIt()
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, Token));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token));
        var production = await BeginRecoveryAsync(fixture, watches, volume);
        var recovery = RecoveryOf(volume);
        try
        {
            await volume.DisposeAsync().AsTask().WaitAsync(Token);
            await source.DisposeAsync().AsTask().WaitAsync(Token);
        }
        finally
        {
            production.Release();
        }

        Assert.IsTrue(fixture.LastProductionToken.IsCancellationRequested);
        Assert.IsTrue(recovery.IsCompleted, "the last detach waited for the superseded recovery");
    }

    /// <summary>Starts the watch, faults it and returns the gate its recovery's scan is held at.</summary>
    async Task<TestGate> BeginRecoveryAsync(SharedScanFixture fixture, ScriptedWatchSource watches, FileIndex volume)
    {
        await volume.StartWatchingAsync(Token).WaitAsync(Token);
        var production = fixture.HoldProduction();
        watches.Watches.Single().FailVolume(new IOException("the journal wrapped"));
        await production.Entered.WaitAsync(Token);
        return production;
    }

    static Task RecoveryOf(FileIndex index) => index.TryGetRecoveryCompletionForTest(out var recovery)
        ? recovery
        : throw new InvalidOperationException("The fault queued no recovery.");
}
