using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The stale-sibling sweep runs once when a scan takes the canonical owner lock: at open, and on a rescan
///     that moves a privately scanned root into a slot another index has freed, before that rescan renames
///     the slot's file aside.
/// </summary>
[TestClass]
public sealed class FileIndexRescanSweepTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task Rescan_TakingAFreedCanonicalSlot_SweepsStaleSiblingsAndKeepsItsOwnRenamedAsideFile()
    {
        using var fixture = new SharedScanFixture(diskCache: true);
        var blockFileName = CacheDirectory.BlockFileName(fixture.Volume, fixture.VolumeSerial);
        var owner = await fixture.OpenAsync(fixture.Volume, Token);
        FileIndex privateIndex;
        try
        {
            privateIndex = await FileIndex.OpenAsync(
                fixture.Options(fixture.Volume, tag: new CacheTag("TEST", 1)), Token);
        }
        finally
        {
            await owner.DisposeAsync();
        }

        await using var scanned = privateIndex;
        Assert.AreEqual(CacheLocation.PrivateFallback, scanned.Status.Block!.CacheLocation);
        var staleRetired = PlantSibling(fixture, blockFileName + ".retired-planted");
        var staleGrowing = PlantSibling(fixture, blockFileName + ".growing-planted");
        var production = fixture.HoldProduction();
        var rescan = scanned.RescanAsync(Token);
        try
        {
            await production.Entered.WaitAsync(Token);

            Assert.IsFalse(File.Exists(staleRetired), "the rescan that took the slot swept a stale renamed-aside file");
            Assert.IsFalse(File.Exists(staleGrowing), "the rescan that took the slot swept a stale growth replacement");
            var renamedAside = Directory.GetFiles(fixture.CacheDirectoryPath, blockFileName + ".retired-*");
            Assert.HasCount(1, renamedAside, "the rescan renamed the slot's file aside after the sweep, and kept it");
        }
        finally
        {
            production.Release();
        }

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await rescan.WaitAsync(Token)).Outcome);
        Assert.AreEqual(CacheLocation.OwnedCanonical, scanned.Status.Block!.CacheLocation);
    }

    /// <summary>
    ///     A rescan that took the freed slot and is then cancelled at its initial write-gate wait has moved
    ///     nothing, so it gives back the owner lock it took: an independent cache-only open adopts the valid
    ///     cache rather than reading it as in use, while the cancelled index keeps its private block.
    /// </summary>
    [TestMethod]
    public async Task Rescan_CancelledAtTheWriteGateAfterTakingAFreedSlot_ReleasesTheOwnerLockItTook()
    {
        using var fixture = new SharedScanFixture(diskCache: true);
        var blockFileName = CacheDirectory.BlockFileName(fixture.Volume, fixture.VolumeSerial);
        var swept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = await fixture.OpenAsync(fixture.Volume, Token);
        FileIndex privateIndex;
        try
        {
            privateIndex = await FileIndex.OpenAsync(fixture.Options(fixture.Volume, tag: new CacheTag("TEST", 1)) with
            {
                Diagnostics = line =>
                {
                    if (line.Contains("sweeping a stale", StringComparison.Ordinal))
                    {
                        swept.TrySetResult();
                    }
                }
            }, Token);
        }
        finally
        {
            await owner.DisposeAsync();
        }

        await using var scanned = privateIndex;
        Assert.AreEqual(CacheLocation.PrivateFallback, scanned.Status.Block!.CacheLocation);
        PlantSibling(fixture, blockFileName + ".retired-planted");
        await scanned.WaitForRootWriteGateForTest(Token);
        try
        {
            using var rescanCancellation = new CancellationTokenSource();
            var rescan = scanned.RescanAsync(rescanCancellation.Token);
            // The sweep runs once the rescan holds the owner lock, before it waits for the held write gate.
            await swept.Task.WaitAsync(Token);
            await rescanCancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => rescan.WaitAsync(Token));
        }
        finally
        {
            scanned.ReleaseRootWriteGateForTest();
        }

        Assert.AreEqual(CacheLocation.PrivateFallback, scanned.Status.Block!.CacheLocation,
            "the cancelled rescan published nothing");
        await using var cacheOnly = await FileIndex.OpenAsync(
            fixture.Options(fixture.Volume, CacheMode.ExistingOnly), Token);
        Assert.AreEqual(RootState.Ready, cacheOnly.Status.State,
            $"the cancelled rescan gave back the owner lock, so the valid cache is adoptable (failure: {cacheOnly.Status.Failure?.Kind})");
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, cacheOnly.Status.Block!.Origin);
    }

    [TestMethod]
    public async Task Rescan_OfARootThatAlreadyHoldsTheSlot_DoesNotSweep()
    {
        using var fixture = new SharedScanFixture(diskCache: true);
        var blockFileName = CacheDirectory.BlockFileName(fixture.Volume, fixture.VolumeSerial);
        await using var index = await fixture.OpenAsync(fixture.Volume, Token);
        var sibling = PlantSibling(fixture, blockFileName + ".retired-planted");

        Assert.AreEqual(RootOperationOutcome.Succeeded, (await index.RescanAsync(Token)).Outcome);

        Assert.IsTrue(File.Exists(sibling), "a rescan that already held the owner lock took nothing and swept nothing");
    }

    static string PlantSibling(SharedScanFixture fixture, string fileName)
    {
        var path = Path.Combine(fixture.CacheDirectoryPath, fileName);
        File.WriteAllText(path, "leftover from a killed process");
        return path;
    }
}
