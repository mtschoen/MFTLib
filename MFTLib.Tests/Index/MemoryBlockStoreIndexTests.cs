using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A whole index over the memory block store and stated volume facts, with no disk at all: the volume's root and
///     the cache directory are names that are never created. Covers the cache paths the store carries (cold scan,
///     warm start, rescan publication, cache commands) and the stated-presence fact that lets a root with no host
///     directory open.
/// </summary>
[TestClass]
public sealed class MemoryBlockStoreIndexTests : IDisposable
{
    const ulong VolumeSerial = 0x5EED;
    static readonly VolumeKey Volume = new('Q');

    readonly MemoryBlockStore _store = new(new FakeTimeProvider());
    readonly string _cacheDirectory = Path.Combine(Path.GetTempPath(), $"mftlib-memory-cache-{Guid.NewGuid():N}");
    readonly SyntheticMftProducer _producer = new(_ =>
        [new SyntheticRow(5, ".", 5) { IsDirectory = true }, new SyntheticRow(16, "a.txt", 5) { Size = 3 }]);

    string CanonicalPath => Path.Combine(_cacheDirectory, BlockFile.BlockFileName(Volume, VolumeSerial));

    public void Dispose() => _store.Dispose();

    FileIndexOptions Options(CacheMode mode, bool? rootPresent = true) => new()
    {
        Root = Volume,
        CacheMode = mode,
        CacheDirectory = _cacheDirectory,
        BlockStore = _store,
        MftSource = SyntheticIndexSource.Create(_producer),
        StatedRootPresence = rootPresent,
        VolumeFacts = (_, _) => new VolumeFacts(true, Volume, $"{Volume.Letter}:\\", VolumeSerial, true,
            DriveType.Fixed, "NTFS")
    };

    [TestMethod]
    public async Task Persistent_ColdScansIntoTheStoreAndWarmStartsTheNextOpen()
    {
        await using (var first = await FileIndex.OpenAsync(Options(CacheMode.Persistent), CancellationToken.None))
        {
            Assert.AreEqual(BlockOrigin.ProducedByScan, first.Status.Block!.Origin);
            Assert.AreEqual(CacheLocation.OwnedCanonical, first.Status.Block.CacheLocation);
        }

        Assert.IsTrue(_store.Exists(CanonicalPath));
        await using var second = await FileIndex.OpenAsync(Options(CacheMode.ExistingOnly), CancellationToken.None);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, second.Status.Block!.Origin);
    }

    [TestMethod]
    public async Task SecondWritingIndex_OverTheSameStore_FallsBackToAPrivateBlock()
    {
        await using var owner = await FileIndex.OpenAsync(Options(CacheMode.Persistent), CancellationToken.None);
        var other = Options(CacheMode.Persistent) with { MftSource = SyntheticIndexSource.Create(_producer) };

        await using var contender = await FileIndex.OpenAsync(other, CancellationToken.None);

        Assert.AreEqual(CacheLocation.PrivateFallback, contender.Status.Block!.CacheLocation);
    }

    [TestMethod]
    public async Task Rescan_PublishesTheNewBlockAndDeletesTheRetiredNameOnRelease()
    {
        await using (var index = await FileIndex.OpenAsync(Options(CacheMode.Persistent), CancellationToken.None))
        {
            var rescan = await index.RescanAsync(CancellationToken.None);
            Assert.AreEqual(RootOperationOutcome.Succeeded, rescan.Outcome);
            Assert.AreEqual(BlockOrigin.ProducedByScan, index.Status.Block!.Origin);
        }

        CollectionAssert.AreEquivalent(new[] { CanonicalPath, BlockOwnerLock.LockPathFor(CanonicalPath) },
            _store.EnumerateEntries(_cacheDirectory, "*").Select(entry => entry.Path).ToArray());
    }

    [TestMethod]
    public async Task CacheCommands_ReportInUseWhileOwnedThenInspectAndDelete()
    {
        await using (await FileIndex.OpenAsync(Options(CacheMode.Persistent), CancellationToken.None))
        {
            Assert.AreEqual(CachedBlockAvailability.InUse,
                CacheDirectory.InspectCached(_store, _cacheDirectory, null, null).Single().Availability);
            Assert.AreEqual(CachedBlockDeletionOutcome.InUse,
                CacheDirectory.DeleteCached(_store, _cacheDirectory, null, null).Single().Outcome);
        }

        Assert.AreEqual(CachedBlockAvailability.Available,
            CacheDirectory.InspectCached(_store, _cacheDirectory, null, null).Single().Availability);
        Assert.AreEqual(CachedBlockDeletionOutcome.Deleted,
            CacheDirectory.DeleteCached(_store, _cacheDirectory, null, null).Single().Outcome);
        Assert.IsFalse(_store.Exists(CanonicalPath));
        Assert.IsTrue(_store.Exists(BlockOwnerLock.LockPathFor(CanonicalPath)));
    }

    [TestMethod]
    public void InspectCached_OfABlockWithNoValidHeader_ReportsItInvalid()
    {
        _store.PrepareDirectory(_cacheDirectory);
        var (owner, view, _) = _store.CreateMapping(CanonicalPath, 2 * 4096, deleteOnClose: false);
        owner.Dispose();
        view.Dispose();

        var status = CacheDirectory.InspectCached(_store, _cacheDirectory, null, null).Single();

        Assert.AreEqual(CachedBlockAvailability.Invalid, status.Availability);
        Assert.AreEqual(BlockValidationResult.WrongMagic, status.Validation);
    }

    [TestMethod]
    public async Task Disabled_ScansIntoAnUnnamedBlockAndLeavesTheStoreEmpty()
    {
        await using (var index = await FileIndex.OpenAsync(Options(CacheMode.Disabled), CancellationToken.None))
        {
            Assert.AreEqual(RootState.Ready, index.Status.State);
            Assert.IsFalse(index.Status.Block!.CacheLocation.HasValue);
        }

        Assert.IsFalse(_store.DirectoryExists(_cacheDirectory));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void BrokerSection_InTheMemoryStore_IsRefused()
    {
        var options = new BlockFileCreateOptions
        {
            Path = CanonicalPath,
            Root = Volume,
            VolumeSerial = VolumeSerial,
            ProducerKind = ProducerKind.Mft,
            SlotCapacity = 64,
            NameEntryCapacity = 64,
            NamePoolCapacity = 4096,
            DeltaCapacity = BlockLayout.ComputeDeltaCapacity(64),
            Store = _store
        };

        Assert.ThrowsExactly<NotSupportedException>(
            () => NamedBlockSection.Create(options, NamedBlockSection.BuildSectionName(Volume)));
        Assert.IsFalse(File.Exists(CanonicalPath));
    }

    [TestMethod]
    public async Task StatedAbsentRoot_SettlesOfflineWithoutAScan()
    {
        await using var index = await FileIndex.OpenAsync(Options(CacheMode.Persistent, rootPresent: false),
            CancellationToken.None);

        Assert.AreEqual(RootState.Offline, index.Status.State);
        Assert.IsEmpty(_producer.ProducedVolumes);
    }

    [TestMethod]
    public async Task StatedAbsentDirectory_SkipsFinalPathAndSettlesOffline()
    {
        var existingHostDirectory = Path.GetTempPath();
        var finalPathCalls = 0;
        var diagnostics = new List<string>();
        var options = Options(CacheMode.Persistent, rootPresent: false) with
        {
            Root = RootKey.FromDirectory(existingHostDirectory),
            FinalPath = _ =>
            {
                finalPathCalls++;
                return new FinalPathResolution(null, "should not run");
            },
            Diagnostics = diagnostics.Add
        };

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        Assert.AreEqual(RootState.Offline, index.Status.State);
        Assert.AreEqual(0, finalPathCalls);
        Assert.IsEmpty(diagnostics);
        Assert.IsEmpty(_producer.ProducedVolumes);
    }

    [TestMethod]
    public async Task StatedPresentVirtualDirectory_RunsFinalPathResolverAndOpens()
    {
        var virtualDirectory = Path.Combine(_cacheDirectory, "virtual-dir");
        var resolvedTarget = Path.Combine(_cacheDirectory, "resolved-dir");
        var producer = new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(5, ".", 5) { IsDirectory = true },
            new SyntheticRow(17, "resolved-dir", 5) { IsDirectory = true },
            new SyntheticRow(18, "a.txt", 17) { Size = 3 }
        ]);
        var finalPathInputs = new List<string>();
        var factsHostPaths = new List<string>();
        var options = new FileIndexOptions
        {
            Root = RootKey.FromDirectory(virtualDirectory),
            CacheMode = CacheMode.Persistent,
            CacheDirectory = _cacheDirectory,
            BlockStore = _store,
            MftSource = SyntheticIndexSource.Create(producer),
            StatedRootPresence = true,
            FinalPath = path =>
            {
                finalPathInputs.Add(path);
                return new FinalPathResolution(resolvedTarget, null);
            },
            VolumeFacts = (_, hostPath) =>
            {
                factsHostPaths.Add(hostPath);
                return new VolumeFacts(true, Volume, _cacheDirectory, VolumeSerial, true,
                    DriveType.Fixed, "NTFS");
            }
        };

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(virtualDirectory, finalPathInputs.Single());
        Assert.AreEqual(resolvedTarget, factsHostPaths.Single());
    }
}
