using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Watch;

namespace MFTLib.Tests;

// The cache verb: listing and clearing cached blocks, including blocks that are in use or cannot be deleted.
public sealed partial class WatchVerbTests
{
    [TestMethod]
    public async Task Run_CacheAfterACachedOpen_ListsTheBlockAndClearRemovesIt()
    {
        await using var handle = BrokerTestHarness.StartInProcess(Volumes(), new FakeTimeProvider());
        var cacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache");
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        await HostOver(_ => { }).RunThroughBrokerAsync(new WatchArguments(WatchVerb.Rescan, [new VolumeKey('X')]) { CacheDirectory = cacheDirectory }, session, TestContext.CancellationToken);

        var listing = new List<string>();
        var clearing = new List<string>();
        var afterwards = new List<string>();

        Assert.AreEqual(0, HostOver(listing.Add).Run(["cache", "--cache-directory", cacheDirectory]));
        Assert.AreEqual(0, HostOver(clearing.Add).Run(["cache", "X", "--cache-directory", cacheDirectory, "--clear"]));
        Assert.AreEqual(0, HostOver(afterwards.Add).Run(["cache", "--cache-directory", cacheDirectory]));

        Assert.ContainsSingle(line => line.StartsWith("X: ", StringComparison.Ordinal), listing, string.Join(Environment.NewLine, listing));
        Assert.ContainsSingle(line => line.Trim() == "X: Deleted",
clearing, string.Join(Environment.NewLine, clearing));
        Assert.DoesNotContain(line => line.StartsWith("Deleted block file '", StringComparison.Ordinal), clearing,
            "Cache clearing reports deletion through results only: " + string.Join(Environment.NewLine, clearing));
        Assert.AreEqual(0, afterwards.Count(line => line.StartsWith("X: ", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(CachedBlockDeletionOutcome.InUse)]
    [DataRow(CachedBlockDeletionOutcome.Failed)]
    public void Run_CacheClearWithAnUnavailableBlock_AttemptsEveryBlockAndReturnsOne(CachedBlockDeletionOutcome unavailableOutcome)
    {
        var root = Path.Combine(TemporaryDirectoryPath, "cache");
        var unavailable = CreateCacheBlock(root, 'T');
        var available = new[]
        {
            CreateCacheBlock(root, 'U'),
            CreateCacheBlock(root, 'V'),
            CreateCacheBlock(root, 'W')
        };
        using var owner = unavailableOutcome == CachedBlockDeletionOutcome.InUse
            ? BlockOwnerLock.TryAcquire(unavailable)
            : null;
        if (unavailableOutcome == CachedBlockDeletionOutcome.InUse)
        {
            Assert.IsNotNull(owner);
        }

        var listing = new List<string>();
        Assert.AreEqual(0, HostOver(listing.Add).Run(["cache", "--cache-directory", root]));
        Assert.AreEqual(4, listing.Count(line => line.Contains(" bytes, ", StringComparison.Ordinal)));
        Assert.DoesNotContain(line => line.StartsWith("  ", StringComparison.Ordinal), listing);
        Assert.IsTrue(available.Append(unavailable).All(File.Exists));

        CacheDirectory.Hooks._beforeDelete = path =>
        {
            if (path == unavailable && unavailableOutcome == CachedBlockDeletionOutcome.Failed)
            {
                File.Delete(path);
                Directory.CreateDirectory(path);
            }
        };
        var clearing = new List<string>();

        var result = HostOver(clearing.Add).Run(["cache", "--clear", "--cache-directory", root]);

        var outcomes = clearing.Where(line => line.StartsWith("  ", StringComparison.Ordinal)).ToArray();
        Assert.HasCount(4, outcomes, string.Join(Environment.NewLine, clearing));
        foreach (var letter in new[] { 'U', 'V', 'W' })
        {
            Assert.ContainsSingle(line => line == $"  {letter}: Deleted", outcomes);
        }
        Assert.ContainsSingle(line => unavailableOutcome == CachedBlockDeletionOutcome.Failed
            ? line.StartsWith("  T: Failed (", StringComparison.Ordinal) && line.EndsWith(')')
            : line == "  T: InUse", outcomes);
        Assert.IsTrue(available.All(path => !File.Exists(path)));
        Assert.IsTrue(unavailableOutcome == CachedBlockDeletionOutcome.InUse
            ? File.Exists(unavailable)
            : Directory.Exists(unavailable));
        Assert.AreEqual(1, result);
    }

    [TestMethod]
    public void Run_CacheClearWithoutBlocks_ReturnsZero()
    {
        var root = Path.Combine(TemporaryDirectoryPath, "cache");
        Directory.CreateDirectory(root);
        var lines = new List<string>();

        Assert.AreEqual(0, HostOver(lines.Add).Run(["cache", "--clear", "--cache-directory", root]));

        Assert.IsEmpty(lines);
    }

    static string CreateCacheBlock(string directory, char letter)
    {
        Directory.CreateDirectory(directory);
        var path = TestBlocks.CanonicalPath(directory, new VolumeKey(letter), 1);
        File.WriteAllText(path, "deliberately invalid block content");
        return path;
    }
}
