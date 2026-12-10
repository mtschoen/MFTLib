using System.Collections.Concurrent;
using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>Client block sections over in-memory blocks, each with a lifetime that records its disposal.</summary>
sealed class TestBlockSections : IDisposable
{
    static readonly MemoryBlockStore AnonymousStore = CreateAnonymousStore();

    readonly ConcurrentDictionary<string, (BlockFile Block, RecordingLifetime Lifetime)> _sections =
        new(StringComparer.Ordinal);

    public (string SectionName, BlockFile Block, IDisposable Lifetime) Create(VolumeKey volume,
        BlockFileCreateOptions options)
    {
        var sectionName = NamedBlockSection.BuildSectionName(volume);
        var block = BlockFile.Create(options);
        var lifetime = new RecordingLifetime();
        _sections[sectionName] = (block, lifetime);
        return (sectionName, block, lifetime);
    }

    public BlockFile? Resolve(string sectionName) =>
        _sections.TryGetValue(sectionName, out var section) ? section.Block : null;

    /// <summary>Throws unless exactly one section was created, so a test that expects one scan fails when it sees two.</summary>
    public (string SectionName, BlockFile Block, RecordingLifetime Lifetime) Single()
    {
        var (sectionName, section) = _sections.Single();
        return (sectionName, section.Block, section.Lifetime);
    }

    public IReadOnlyList<(BlockFile Block, RecordingLifetime Lifetime)> All() => _sections.Values.ToList();

    /// <summary>The one section created so far for <paramref name="volume" />.</summary>
    public (string SectionName, BlockFile Block, RecordingLifetime Lifetime) ForVolume(VolumeKey volume)
    {
        volume = volume.Validated();
        var (sectionName, section) = _sections.Single(pair =>
            pair.Key.StartsWith($"{BlockSectionNaming.Prefix}{volume}-", StringComparison.Ordinal));
        return (sectionName, section.Block, section.Lifetime);
    }

    public void Dispose()
    {
        foreach (var (block, _) in _sections.Values)
        {
            block.Dispose();
        }
    }

    /// <summary>Every call names a new block in memory, so scans that overlap never share a block.</summary>
    public static MftBlockProduceRequest Target(ulong volumeSerial = 123) => new()
    {
        Volume = 'C',
        VolumeSerial = volumeSerial,
        BlockPath = Path.Combine(Path.GetTempPath(), $"broker-process-block-{Guid.NewGuid():N}.bin"),
        Store = AnonymousStore,
        DeleteOnClose = true
    };

    static MemoryBlockStore CreateAnonymousStore()
    {
        var store = new MemoryBlockStore(EpochTimeProvider.Instance);
        store.PrepareDirectory(Path.GetTempPath());
        return store;
    }

    sealed class EpochTimeProvider : TimeProvider
    {
        public static readonly EpochTimeProvider Instance = new();
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}

sealed class RecordingLifetime : IDisposable
{
    readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _disposeCount;

    /// <summary>How many times the lifetime was disposed; the client releases each section exactly once.</summary>
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public bool IsDisposed => DisposeCount > 0;

    /// <summary>Completes the first time the lifetime is disposed.</summary>
    public Task Disposed => _disposed.Task;

    public void Dispose()
    {
        Interlocked.Increment(ref _disposeCount);
        _disposed.TrySetResult();
    }
}
