using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

sealed class CheckpointLossFixture : IDisposable
{
    public const ulong CachedJournalIdentifier = 0xABCD;
    public const long CachedNextUsn = 1_000_000;
    public static readonly DateTime FixedMoment = new(2026, 9, 21, 0, 0, 0, DateTimeKind.Utc);

    readonly Dictionary<VolumeKey, IndexTreeFixture> _trees = [];

    public CheckpointLossFixture(params char[] driveLetters) : this(true, driveLetters)
    {
    }

    public CheckpointLossFixture(bool seedDocuments, params char[] driveLetters)
        : this(seedDocuments, diskCache: false, driveLetters)
    {
    }

    CheckpointLossFixture(bool seedDocuments, bool diskCache, char[] driveLetters)
    {
        var letters = driveLetters is { Length: > 0 } ? driveLetters : ['T'];
        try
        {
            foreach (var letter in letters)
            {
                var key = new VolumeKey(char.ToUpperInvariant(letter));
                _trees[key] = new IndexTreeFixture(seedDocuments, diskCache, memoryTree: true);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>A fixture whose cache is on disk, for a test whose point is the real block file.</summary>
    public static CheckpointLossFixture OnDisk(params char[] driveLetters) => new(true, diskCache: true, driveLetters);

    public string CacheDirectory => _trees.First().Value.CacheDirectory;

    /// <summary>The store that holds <see cref="CacheDirectory" />.</summary>
    internal BlockStore CacheStore => _trees.First().Value.CacheStore;

    public SyntheticRoot Root(char driveLetter = 'T')
    {
        var key = new VolumeKey(char.ToUpperInvariant(driveLetter));
        var fixture = _trees[key];
        var serial = key.Letter == 'U' ? 0x0BADBEEFu : 0x0BADF00Du;
        return SyntheticRoot.Create(key, fixture.TreeRoot, serial);
    }

    public FileIndexOptions Options(MftBlockProducer? producer = null,
        IIndexWatchSource? watchSource = null, CacheMode cacheMode = CacheMode.Persistent,
        SyntheticRoot? root = null, char driveLetter = 'T')
    {
        var chosen = root ?? Root(driveLetter);
        return TreeOf(chosen).WithTree(_trees.First().Value.WithCache(new FileIndexOptions
        {
            CacheMode = cacheMode,
            MftSource = new MftIndexSource(producer ?? ProduceMftShapedBlock, watchSource)
        }.WithSyntheticRoot(chosen)));
    }

    /// <summary>Points <paramref name="options" /> at the in-memory tree of the root on <paramref name="driveLetter" />.</summary>
    internal FileIndexOptions WithTree(FileIndexOptions options, char driveLetter = 'T') =>
        _trees[new VolumeKey(char.ToUpperInvariant(driveLetter))].WithTree(options);

    /// <summary>The tree that holds <paramref name="root" />'s directory: each root has its own, and an index reads only the tree its options name.</summary>
    IndexTreeFixture TreeOf(SyntheticRoot root) => _trees.Values.First(tree => tree.TreeRoot == root.RootDirectory);

    static VolumeKey VolumeOf(RootKey root) =>
        root.TryGetVolume(out var volume) ? volume : throw new InvalidOperationException($"Journal windows are volume-only, got {root}.");

    public async Task Seed(FileIndexOptions? options = null, CancellationToken cancellationToken = default)
    {
        var baseOptions = options ?? Options();
        var perRoot = options?.Root is not null
            ? [baseOptions]
            : _trees.Keys.Select(key => _trees[key].WithTree(baseOptions.WithSyntheticRoot(Root(key.Letter)))).ToArray();
        using var journals = JournalWindows.ForVolumes(
            perRoot.ToDictionary(each => VolumeOf(each.Root!.Value), _ => HealthyWindow));
        foreach (var each in perRoot)
        {
            await using var index = await FileIndex.OpenAsync(each, cancellationToken);
            var status = index.Status;
            Assert.AreEqual(BlockOrigin.ProducedByScan, status.Block!.Origin);
            Assert.IsNull(status.Watch.CheckpointLoss);
        }
    }

    public async Task<FileIndex> OpenAdoptingAnUnresumableBlockAsync(
        ScriptedWatchSource source, CancellationToken cancellationToken)
    {
        await Seed(Options(watchSource: source.IndexSource), cancellationToken);
        using var journal = JournalWindows.Journal(
            firstUsn: CachedNextUsn + 500, nextUsn: CachedNextUsn + 4_000);
        return await FileIndex.OpenAsync(Options(watchSource: source.IndexSource,
            cacheMode: CacheMode.ExistingOnly), cancellationToken);
    }

    public static Task<MftBlockProduceResult> ProduceMftShapedBlock(
        MftBlockProduceRequest request, CancellationToken cancellationToken) =>
        SeededBlocks.Produce(request, CachedJournalIdentifier, CachedNextUsn, FixedMoment);

    public static SyntheticJournalWindow HealthyWindow =>
        JournalWindows.Window(CachedJournalIdentifier, 0, CachedNextUsn);

    public static SyntheticJournalWindow TrimmedWindow =>
        JournalWindows.Window(CachedJournalIdentifier, CachedNextUsn + 500, CachedNextUsn + 4_000);

    public void Dispose()
    {
        Exception? firstException = null;
        foreach (var tree in _trees.Values)
        {
            try
            {
                tree.Dispose();
            }
            catch (Exception ex)
            {
                firstException ??= ex;
            }
        }

        if (firstException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstException).Throw();
        }
    }
}
