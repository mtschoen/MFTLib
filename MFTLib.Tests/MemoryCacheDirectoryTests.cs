using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The memory half of the test package's cache surface: <see cref="MemoryCacheDirectory" /> and the
///     <see cref="SyntheticBlock" />, <see cref="SyntheticCacheSlot" /> and stated-presence members that take it, judged
///     through real index opens. Nothing here touches the disk: the volume root and the cache directory are names
///     that are never created, and every test checks that neither appeared.
/// </summary>
[TestClass]
[DoNotParallelize] // Temporarily changes the process-wide TMPDIR on Linux.
public sealed class MemoryCacheDirectoryTests : IDisposable
{
    const ulong Serial = 0x4D454D;
    static readonly VolumeKey Volume = new('M');
    static readonly DateTime Moment = new(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);

    readonly MemoryCacheDirectory _cache = new(new FakeTimeProvider(Moment));
    readonly string _volumeRoot = Path.Combine(Path.GetTempPath(), $"mftlib-memory-volume-{Guid.NewGuid():N}");

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    public void Dispose()
    {
        _cache.Dispose();
        MemoryCacheGuard.RequireNothingOnDisk(_cache);
        Assert.IsFalse(Directory.Exists(_volumeRoot), "the stated-present volume root was created on disk");
    }

    static SyntheticRow[] Rows() =>
    [
        new SyntheticRow(5, ".", 5) { IsDirectory = true, LastWriteTime = Moment },
        new SyntheticRow(16, "a.txt", 5) { Size = 3, LastWriteTime = Moment }
    ];

    static SyntheticBlockOptions BlockOptions() => new()
    {
        JournalCursor = new SyntheticJournalCursor(7, 4096),
        ScanTimestamp = Moment
    };

    FileIndexOptions Options(CacheMode mode, SyntheticMftProducer? producer = null) =>
        _cache.Apply(SyntheticVolumeFacts.ApplyPresence(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = Volume,
            Producer = ProducerSelection.MftOnly,
            CacheMode = mode,
            MftSource = producer is null
                ? new MftIndexSource((_, _) => throw new InvalidOperationException("the cache must satisfy the open"))
                : SyntheticIndexSource.Create(producer)
        }, Serial, volume: Volume, volumeRootDirectory: _volumeRoot), isRootPresent: true));

    [TestMethod]
    public void Apply_SetsTheCacheDirectoryToItsPathAndKeepsTheOtherOptions()
    {
        var options = new FileIndexOptions { Root = Volume, CacheMode = CacheMode.ExistingOnly };

        using var cache = CreateCacheWithNonNormalizedTempPath();
        var applied = cache.Apply(options);

        Assert.AreEqual(cache.Path, applied.CacheDirectory);
        Assert.AreEqual(CacheMode.ExistingOnly, applied.CacheMode);
        Assert.AreEqual(Volume, applied.Root);
        Assert.AreEqual(Path.GetFullPath(cache.Path), cache.Path);
        Assert.ThrowsExactly<ArgumentNullException>(() => cache.Apply(null!));
    }

    static MemoryCacheDirectory CreateCacheWithNonNormalizedTempPath()
    {
        if (!OperatingSystem.IsLinux())
        {
            return new MemoryCacheDirectory(new FakeTimeProvider(Moment));
        }

        const string variable = "TMPDIR";
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, Path.Combine(Path.GetTempPath(), "."));
        try
        {
            return new MemoryCacheDirectory(new FakeTimeProvider(Moment));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [TestMethod]
    public async Task WriteCached_WarmStartsACacheOnlyOpenOfAStatedPresentRoot()
    {
        var path = SyntheticBlock.WriteCached(_cache, Volume, Serial, BlockOptions(), Rows());

        Assert.AreEqual(Moment, SyntheticBlock.ReadHeader(_cache, path, Serial).ScanTimestamp);
        await using var index = await FileIndex.OpenAsync(Options(CacheMode.ExistingOnly), Token);

        Assert.AreEqual(SyntheticBlock.CachedPath(_cache.Path, Volume, Serial), path);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, index.Status.Block!.Origin);
        Assert.AreEqual(3, index.Search(new SearchQuery("a.txt", NameMatchMode.Exact), Token).Single().Size);
    }

    [TestMethod]
    public async Task Persistent_ColdScanLeavesABlockTheNextCacheOnlyOpenAdopts()
    {
        await using (var first = await FileIndex.OpenAsync(
                         Options(CacheMode.Persistent, new SyntheticMftProducer(_ => Rows())), Token))
        {
            Assert.AreEqual(BlockOrigin.ProducedByScan, first.Status.Block!.Origin);
        }

        await using var second = await FileIndex.OpenAsync(Options(CacheMode.ExistingOnly), Token);

        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, second.Status.Block!.Origin);
    }

    [TestMethod]
    public async Task Edit_ChangesTheStoredBlockTheNextOpenReads()
    {
        var path = SyntheticBlock.WriteCached(_cache, Volume, Serial, BlockOptions(), Rows());

        SyntheticBlock.Edit(_cache, path, Serial, editor => editor.SetAttributes(16, FileAttributes.Hidden));

        Assert.AreEqual(FileAttributes.Hidden,
            SyntheticBlock.ReadRows(_cache, path, Serial).Single(row => row.Row == 16).Attributes);
        await using var index = await FileIndex.OpenAsync(Options(CacheMode.ExistingOnly), Token);
        Assert.AreEqual(FileAttributes.Hidden,
            index.Search(new SearchQuery("a.txt", NameMatchMode.Exact), Token).Single().Attributes);
    }

    [TestMethod]
    public void Edit_OfAMissingBlockThrows()
    {
        var missing = SyntheticBlock.CachedPath(_cache.Path, Volume, Serial);

        Assert.ThrowsExactly<InvalidOperationException>(() => SyntheticBlock.Edit(_cache, missing, Serial, _ => { }));
        Assert.ThrowsExactly<ArgumentNullException>(() => SyntheticBlock.Edit(null!, missing, Serial, _ => { }));
    }

    [TestMethod]
    public async Task HeldSlot_MakesACacheOnlyOpenInUseAndTheCacheCommandsReportIt()
    {
        SyntheticBlock.WriteCached(_cache, Volume, Serial, BlockOptions(), Rows());

        using (SyntheticCacheSlot.Acquire(_cache, Volume, Serial))
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => SyntheticCacheSlot.Acquire(_cache, Volume, Serial));
            await using var contended = await FileIndex.OpenAsync(Options(CacheMode.ExistingOnly), Token);
            Assert.AreEqual(RootFailureKind.InUse, contended.Status.Failure?.Kind);
            Assert.AreEqual(CachedBlockAvailability.InUse, _cache.InspectCached().Single().Availability);
            Assert.AreEqual(CachedBlockDeletionOutcome.InUse, _cache.DeleteCached().Single().Outcome);
        }

        var status = _cache.InspectCached([Volume]).Single();
        Assert.AreEqual(CachedBlockAvailability.Available, status.Availability);
        Assert.AreEqual(Moment, status.File.LastWriteTime);
        Assert.AreEqual(CachedBlockDeletionOutcome.Deleted, _cache.DeleteCached([Volume]).Single().Outcome);
        Assert.IsEmpty(_cache.InspectCached());
    }

    [TestMethod]
    public void CacheCommands_OfADirectoryNothingWasWrittenTo_FindNothing()
    {
        Assert.IsEmpty(_cache.InspectCached());
        Assert.IsEmpty(_cache.DeleteCached());
    }

    [TestMethod]
    public async Task Disabled_ScansIntoMemoryAndLeavesNoCachedBlock()
    {
        await using (var index = await FileIndex.OpenAsync(
                         Options(CacheMode.Disabled, new SyntheticMftProducer(_ => Rows())), Token))
        {
            Assert.AreEqual(RootState.Ready, index.Status.State);
        }

        Assert.IsEmpty(_cache.InspectCached());
    }

    [TestMethod]
    public async Task StatedAbsentRoot_SettlesOfflineWithoutAScan()
    {
        var producer = new SyntheticMftProducer(_ => Rows());
        var absent = SyntheticVolumeFacts.ApplyPresence(Options(CacheMode.Persistent, producer), isRootPresent: false);

        await using var index = await FileIndex.OpenAsync(absent, Token);

        Assert.AreEqual(RootState.Offline, index.Status.State);
        Assert.IsEmpty(producer.ProducedVolumes);
    }

    [TestMethod]
    public void ApplyPresence_RequiresFactsFromApply()
    {
        Assert.ThrowsExactly<InvalidOperationException>(
            () => SyntheticVolumeFacts.ApplyPresence(new FileIndexOptions { Root = Volume }, isRootPresent: true));
        Assert.ThrowsExactly<ArgumentNullException>(() => SyntheticVolumeFacts.ApplyPresence(null!, isRootPresent: true));
    }
}
