using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.CatchUpLossTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>
///     The one publish step that a warm adoption, a cold open, a rescan and a recovery share: which replaced
///     block it retires, where it checks closing, and when its test hook runs.
/// </summary>
[TestClass]
public sealed class FileIndexPublicationTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    /// <summary>
    ///     A cache-only view that declined while another index cold-scanned stays attached, so a change routed
    ///     to it hands it an entry into the shared block. A rescan by that view must retire the block rather than
    ///     release it: a listing that borrowed the block before the commit keeps reading mapped rows.
    /// </summary>
    [TestMethod]
    public async Task Rescan_ByADeclinedView_RetiresTheBlockItsRoutedEntryIsStillReading()
    {
        using var fixture = new SharedScanFixture();
        var production = fixture.HoldProduction();
        var opening = fixture.OpenAsync(fixture.Volume, Token);
        FileIndex declinedIndex;
        try
        {
            await production.Entered.WaitAsync(Token);
            declinedIndex = await FileIndex.OpenAsync(
                fixture.Options(RootKey.FromDirectory(fixture.SourcePath), CacheMode.ExistingOnly), Token)
                .WaitAsync(Token);
        }
        finally
        {
            production.Release();
        }

        await using var declined = declinedIndex;
        Assert.AreEqual(RootFailureKind.CacheDeclined, declined.Status.Failure!.Kind);
        FileEntry? routed = null;
        declined.Changed += change => routed ??= change.Entry;
        var volume = await opening.WaitAsync(Token);
        try
        {
            await SharedScanFixture.ApplyAsync(volume, SharedScanFixture.Record(40, 30, "new.txt", UsnReason.FileCreate))
                .WaitAsync(Token);
        }
        finally
        {
            await volume.DisposeAsync();
        }

        Assert.IsNotNull(routed, "the change reached the declined view");
        Assert.IsNull(declined.CurrentBlock, "routing changes does not expose a block through a declined open");
        var source = routed.Value.Parent!.Value;
        var release = source.RootBlock.ReleaseState;
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        release.Hooks._readerAdmitted = () =>
        {
            admitted.TrySetResult();
            resume.Task.Wait(Token);
        };
        Task<IReadOnlyList<FileEntry>> listing;
        try
        {
            listing = Task.Run(() => source.Children(Token), Token);
            await admitted.Task.WaitAsync(Token);
            release.Hooks._readerAdmitted = null;

            Assert.AreEqual(RootOperationOutcome.Succeeded, (await declined.RescanAsync(Token)).Outcome);
            Assert.IsFalse(release.IsReleaseStarted, "the replaced block is retired, not released under its reader");
        }
        finally
        {
            resume.TrySetResult();
        }

        var children = await listing.WaitAsync(Token);
        Assert.AreSequenceEqual(["a.txt", "deeper", "new.txt"],
            children.Select(child => child.Name).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    ///     The only open of a scan is cancelled while its lost-catch-up retry waits inside the write gate to
    ///     publish. The cancellation marks the scan closing before the scan's token is cancelled, so the
    ///     replacement passes its binding; the commit point's closing check still refuses it, and the retry
    ///     restores the lost block's renamed-aside file instead of releasing it.
    /// </summary>
    [TestMethod]
    public async Task Open_LastViewDetachingInTheCommitWindow_DoesNotPublish()
    {
        using var fixture = new SharedScanFixture();
        var production = 0;
        fixture.BeforeProduction = () => production++;
        fixture.CatchUpLoss = () => production == 1 ? StandardCatchUpLoss('T') : null;
        var diagnostics = new ConcurrentQueue<string>();
        var cleanedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishes = 0;
        var hooks = new FileIndex.IndexHooks
        {
            PublishInsideWriteGate = () =>
            {
                if (++publishes == 2)
                {
                    publishEntered.TrySetResult();
                    publishResume.Task.Wait(Token);
                }
            },
            DisposedFlagSet = () =>
            {
                publishResume.TrySetResult();
                cleanedUp.Task.Wait(Token);
            }
        };
        var options = fixture.Options(fixture.Volume) with
        {
            Diagnostics = line =>
            {
                diagnostics.Enqueue(line);
                if (line.StartsWith("Deleted block file", StringComparison.Ordinal))
                {
                    cleanedUp.TrySetResult();
                }
            }
        };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var opening = FileIndex.OpenWithHooksAsync(options, hooks, cancellation.Token);
        try
        {
            await publishEntered.Task.WaitAsync(Token);
            await cancellation.CancelAsync();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => opening.WaitAsync(Token));
        }
        finally
        {
            publishResume.TrySetResult();
            cleanedUp.TrySetResult();
        }

        Assert.AreEqual(2, production);
        Assert.Contains(line => line.Contains("removing the partial replacement", StringComparison.Ordinal),
            diagnostics, "the refused replacement gave the slot back to the lost block's file");
        Assert.DoesNotContain(line => line.Contains("after its block was released", StringComparison.Ordinal),
            diagnostics, "nothing was published, so the lost block was not replaced");
    }

    /// <summary>
    ///     A rescan whose only caller's index is disposed while it produces does not publish, even though the caller's
    ///     token was never cancelled: abandonment is read from the caller's view, marked disposed before its disposal
    ///     cancels anything. The sibling index sharing the scan keeps the block it had.
    /// </summary>
    [TestMethod]
    public async Task Rescan_WhoseOnlyCallersIndexIsDisposedDuringProduction_DoesNotPublish()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, Token);
        var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token);
        var before = volume.CurrentBlock;
        var production = fixture.HoldProduction();
        var rescan = source.RescanAsync(Token);
        await production.Entered.WaitAsync(Token);
        // Runs on the disposing call once the view is marked disposed and before its disposal token is cancelled.
        source.Hooks.DisposedFlagSet = () =>
        {
            production.Release();
            rescan.Wait(Token);
        };

        await source.DisposeAsync();

        var result = await rescan.WaitAsync(Token);
        Assert.AreEqual(RootOperationOutcome.Failed, result.Outcome);
        Assert.IsInstanceOfType<OperationCanceledException>(result.Exception);
        Assert.AreSame(before, volume.CurrentBlock, "the abandoned rescan published nothing");
        Assert.AreEqual(2, fixture.ProductionCount, "the rescan produced before it was refused");
    }

    /// <summary>
    ///     The publish hook the creating index installs runs on every publish attempt of its scan: a cold open,
    ///     each attempt of a lost-catch-up retry, a warm adoption and a rescan. A sibling that attaches to the
    ///     published block publishes nothing.
    /// </summary>
    [TestMethod]
    public async Task PublishHook_InstalledByTheCreator_CountsEveryPublishAttemptOfItsScan()
    {
        using var fixture = new SharedScanFixture();
        var production = 0;
        fixture.BeforeProduction = () => production++;
        fixture.CatchUpLoss = () => production == 1 ? StandardCatchUpLoss('T') : null;
        var coldPublishes = 0;
        await using (var cold = await FileIndex.OpenWithHooksAsync(fixture.Options(fixture.Volume),
                         new FileIndex.IndexHooks { PublishInsideWriteGate = () => coldPublishes++ }, Token))
        {
            Assert.AreEqual(2, coldPublishes, "the open published its lost block and then its retry");
            await using (var sibling = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), Token))
            {
                Assert.AreEqual(RootState.Ready, sibling.Status.State);
            }

            Assert.AreEqual(2, coldPublishes, "an attach to the published block publishes nothing");
            Assert.AreEqual(RootOperationOutcome.Succeeded, (await cold.RescanAsync(Token)).Outcome);
            Assert.AreEqual(3, coldPublishes, "a rescan publishes once");
        }

        var warmPublishes = 0;
        await using var warm = await FileIndex.OpenWithHooksAsync(fixture.Options(fixture.Volume),
            new FileIndex.IndexHooks { PublishInsideWriteGate = () => warmPublishes++ }, Token);

        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, warm.Status.Block!.Origin);
        Assert.AreEqual(CacheLocation.OwnedCanonical, warm.Status.Block.CacheLocation);
        Assert.AreEqual(1, warmPublishes, "a warm adoption publishes once");
        Assert.AreEqual(3, production);
    }

    [TestMethod]
    public async Task Open_WhenWarmPublicationIsAborted_ReleasesItsMappingAndRetainsTheCache()
    {
        using var fixture = new SharedScanFixture();
        await using (var cold = await fixture.OpenAsync(fixture.Volume, Token))
        {
            Assert.AreEqual(BlockOrigin.ProducedByScan, cold.Status.Block!.Origin);
        }

        var mappedView = new TaskCompletionSource<System.IO.MemoryMappedFiles.MemoryMappedViewAccessor>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FaultingBlockStore(fixture.CacheStore)
        {
            MappingOpened = view => mappedView.TrySetResult(view)
        };
        var options = fixture.Options(fixture.Volume, CacheMode.ExistingOnly) with { BlockStore = store };
        var hooks = new FileIndex.IndexHooks
        {
            PublishInsideWriteGate = () => throw new OperationCanceledException("warm publication aborted")
        };

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            FileIndex.OpenWithHooksAsync(options, hooks, Token).WaitAsync(Token));

        Assert.IsTrue(mappedView.Task.IsCompletedSuccessfully, "warm adoption mapped the cache before publication");
        var view = await mappedView.Task;
        Assert.IsTrue(view.SafeMemoryMappedViewHandle.IsClosed);
        await using var reopened = await FileIndex.OpenAsync(options, Token);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, reopened.Status.Block!.Origin);
        Assert.AreEqual(1, fixture.ProductionCount);
    }
}
