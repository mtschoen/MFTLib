using MFTLib.Index;
using MFTLib.Tests.Index;
using MFTLibTestExtensions;

namespace MFTLib.Tests.TestSupport;

sealed class SharedScanFixture : IDisposable
{
    readonly IndexTreeFixture _tree;
    public ulong VolumeSerial { get; } = TestVolumeSerial.GetNext();
    readonly SyntheticMftProducer _producer;
    TestGate? _productionGate;

    /// <summary>Builds the shared tree, its synthetic producer and a cache in memory or on disk.</summary>
    /// <param name="watches">The scripted watch source, or null for none.</param>
    /// <param name="diskCache">True when the test's point is the real cache files: sibling residue or a relative path.</param>
    internal SharedScanFixture(ScriptedWatchSource? watches = null, bool diskCache = false)
    {
        _tree = new IndexTreeFixture(seedDocuments: false, diskCache, memoryTree: true);
        _tree.Tree.AddDirectory(Path.Combine(SourcePath, "deeper"));
        _tree.Tree.AddDirectory(WorkPath);
        _producer = new SyntheticMftProducer(_ => Rows())
        {
            JournalCursor = new SyntheticJournalCursor(7, 4096),
            ScanTimestamp = new DateTime(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc),
            CatchUpLoss = _ => CatchUpLoss?.Invoke(),
            BeforeProduceAsync = async (_, cancellationToken) =>
            {
                LastProductionToken = cancellationToken;
                BeforeProduction?.Invoke();
                if (Volatile.Read(ref _productionGate) is { } gate)
                {
                    gate.MarkEntered();
                    await gate.WaitForReleaseAsync(cancellationToken);
                }

                AfterProductionHold?.Invoke();
            }
        };
        Source = SyntheticIndexSource.Create(_producer, watches);
    }

    internal VolumeScanRegistry Registry { get; } = new();
    internal MftIndexSource Source { get; }
    internal VolumeKey Volume { get; } = new('T');
    internal string TreeRoot => _tree.TreeRoot;
    internal MemoryDirectoryTree Tree => _tree.Tree;
    internal string SourcePath => Path.Combine(TreeRoot, "src");
    internal string WorkPath => Path.Combine(TreeRoot, "work");
    internal string CacheDirectoryPath => _tree.CacheDirectory;
    internal BlockStore CacheStore => _tree.CacheStore;
    internal int ProductionCount => _producer.ProducedVolumes.Count;
    internal CancellationToken LastProductionToken { get; private set; }
    internal Action? BeforeProduction { get; set; }

    /// <summary>Runs in every production once any hold on it is released; a throw fails that production.</summary>
    internal Action? AfterProductionHold { get; set; }
    internal Func<JournalCheckpointLoss?>? CatchUpLoss { get; set; }

    internal TestGate HoldProduction()
    {
        var gate = new TestGate();
        Volatile.Write(ref _productionGate, gate);
        return gate;
    }

    internal FileIndexOptions Options(RootKey root, CacheMode? mode = null, CacheTag tag = default) =>
        _tree.WithTree(_tree.WithCache(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = root,
            CacheMode = mode,
            CacheTag = tag,
            MftSource = Source,
            ScanRegistry = Registry,
            // The tree names no directory on the disk, so a root's final path is the path it was named by.
            FinalPath = path => new FinalPathResolution(path, null)
        }, VolumeSerial, volume: Volume, volumeRootDirectory: TreeRoot)));

    internal Task<FileIndex> OpenAsync(RootKey root, CancellationToken cancellationToken = default) =>
        FileIndex.OpenAsync(Options(root), cancellationToken);

    internal static Task<IReadOnlyList<FileChange>> ApplyAsync(FileIndex index, params UsnJournalEntry[] entries) =>
        Task.Run(() => index.ApplyJournalEntriesAsync(new VolumeKey('T'), entries, new UsnJournalCursor(7, 5001)));

    internal static UsnJournalEntry Record(ulong row, ulong parent, string name, UsnReason reason,
        FileAttributes attributes = FileAttributes.Normal) =>
        JournalEntries.Create(row, 5000, name, reason | UsnReason.Close, attributes, parent,
            timestampUtc: new DateTime(2026, 10, 28, 0, 0, 0, DateTimeKind.Utc));

    static IEnumerable<SyntheticRow> Rows() =>
    [
        new(5, ".", 5) { IsDirectory = true },
        new(30, "src", 5) { IsDirectory = true },
        new(31, "a.txt", 30) { Size = 10 },
        new(32, "work", 5) { IsDirectory = true },
        new(33, "b.txt", 32) { Size = 20 },
        new(34, "deeper", 30) { IsDirectory = true },
        new(35, "c.txt", 34) { Size = 30 }
    ];

    public void Dispose()
    {
        Volatile.Read(ref _productionGate)?.Release();
        _tree.Dispose();
    }
}
