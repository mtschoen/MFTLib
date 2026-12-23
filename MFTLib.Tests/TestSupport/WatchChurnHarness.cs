using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace MFTLib.Tests.TestSupport;

/// <summary>The kind of change a <see cref="WatchChurnHarness" /> run sustains.</summary>
public enum ChurnShape
{
    /// <summary>A new record with a new name each time, so the live file count only rises.</summary>
    Create,

    /// <summary>A live file is deleted and its record reused for a new name, so the live file count holds.</summary>
    CreateThenDelete,

    /// <summary>The files are renamed in turn, each time to a name never used before.</summary>
    RenameToNewNames,

    /// <summary>The files are renamed in turn between two spellings each, so no new name arrives after the first pass.</summary>
    RenameBetweenTwoNames,

    /// <summary>Data changes that leave every name alone.</summary>
    Modify
}

/// <summary>One lineage's growth state after <see cref="NameChanges" /> changes.</summary>
sealed record ChurnCheckpoint(
    long NameChanges,
    int Growths,
    string Refusals,
    BlockCapacities Capacities,
    long BlockBytes,
    long RetiredBytes,
    int RetiredFiles);

/// <summary>
///     One MFT index over a synthetic volume, driven through one block lineage by journal batches of one
///     <see cref="ChurnShape" />. It subscribes to nothing, so what accumulates is what the index itself retains.
/// </summary>
sealed partial class WatchChurnHarness : IAsyncDisposable
{
    const uint FirstFileRecord = 16;
    const int BatchChanges = 4096;

    readonly ConcurrentQueue<string> _diagnostics;
    readonly Func<int> _countRetiredFiles;
    readonly FileIndex _index;
    readonly ushort[] _sequences;
    long _usn = WatchGrowthFixture.StartUsn;

    WatchChurnHarness(FileIndex index, int liveFiles, ConcurrentQueue<string> diagnostics, Func<int> countRetiredFiles)
    {
        _index = index;
        LiveFiles = liveFiles;
        _diagnostics = diagnostics;
        _countRetiredFiles = countRetiredFiles;
        _sequences = new ushort[liveFiles];
        Array.Fill(_sequences, (ushort)1);
        ChurningFiles = liveFiles;
    }

    int LiveFiles { get; }

    /// <summary>How many of the files the delete and rename shapes cycle over; the rest keep their seed names.</summary>
    public int ChurningFiles { get; init; }

    MappedBlock Lineage =>
        (_index.CurrentBlock ?? throw new InvalidOperationException("The root has no block.")).Mapped;

    public long CurrentBlockBytes => Lineage.Block.Length;

    public static async Task<WatchChurnHarness> OpenAsync(string cacheDirectory, BlockStore store,
        IDirectorySource directorySource, string treeRoot, ulong volumeSerial, int liveFiles,
        int distinctSeedNames, int churningFiles, BlockCapacities capacities, CancellationToken cancellationToken)
    {
        var diagnostics = new ConcurrentQueue<string>();
        var producer = new SyntheticMftProducer(_ => SeedRows(liveFiles, distinctSeedNames))
        {
            JournalCursor = new SyntheticJournalCursor(WatchGrowthFixture.JournalIdentifier, WatchGrowthFixture.StartUsn),
            ScanTimestamp = WatchGrowthFixture.Moment,
            Capacities = capacities
        };
        var options = SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = WatchGrowthFixture.Volume,
            Producer = ProducerSelection.Automatic,
            CacheDirectory = cacheDirectory,
            CacheMode = CacheMode.Persistent,
            BlockStore = store,
            MftSource = SyntheticIndexSource.Create(producer, new ScriptedWatchSource()),
            Diagnostics = diagnostics.Enqueue,
            DirectorySource = directorySource
        }, volumeSerial, volume: WatchGrowthFixture.Volume, volumeRootDirectory: treeRoot);
        var index = await FileIndex.OpenAsync(options, cancellationToken);
        return new WatchChurnHarness(index, liveFiles, diagnostics,
            () => store.EnumerateEntries(cacheDirectory, "*.retired-*").Count())
        {
            ChurningFiles = churningFiles
        };
    }

    /// <summary>
    ///     Applies <paramref name="changes" /> changes of <paramref name="shape" /> and returns the state at every
    ///     <paramref name="checkpointEvery" />th one and at the end, each measured after a full collection.
    /// </summary>
    public async Task<IReadOnlyList<ChurnCheckpoint>> RunAsync(ChurnShape shape, long changes, long checkpointEvery,
        CancellationToken cancellationToken)
    {
        var checkpoints = new List<ChurnCheckpoint>();
        var batch = new List<UsnJournalEntry>(BatchChanges * 2);
        var nextCheckpoint = checkpointEvery;
        for (var change = 0L; change < changes; change++)
        {
            Append(batch, shape, change);
            var applied = change + 1;
            if (applied % BatchChanges != 0 && applied != nextCheckpoint && applied != changes)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await _index.ApplyJournalEntriesAsync(WatchGrowthFixture.Volume, batch,
                new UsnJournalCursor(WatchGrowthFixture.JournalIdentifier, _usn));
            batch.Clear();
            if (applied != nextCheckpoint && applied != changes)
            {
                continue;
            }

            // What a collection leaves is what the lineage retains; how often one happens by itself is the runtime's choice.
            Finalization.CollectAndFinalize();
            checkpoints.Add(Measure(applied));
            nextCheckpoint += checkpointEvery;
        }

        return checkpoints;
    }

    ChurnCheckpoint Measure(long changes)
    {
        var lineage = Lineage;
        var block = lineage.Block;
        var growths = _diagnostics.Where(line => line.StartsWith("Grew block file", StringComparison.Ordinal))
            .ToArray();
        var refusals = growths.Select(line => RefusingRegion().Match(line).Groups[1].Value)
            .GroupBy(region => region, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => FormattableString.Invariant($"{group.Key}={group.Count()}"));
        return new ChurnCheckpoint(changes, growths.Length, string.Join(' ', refusals),
            WatchGrowthPlan.CapacitiesOf(block), block.Length, lineage.RetiredBytes, _countRetiredFiles());
    }

    void Append(List<UsnJournalEntry> batch, ChurnShape shape, long change)
    {
        var slot = (int)(change % ChurningFiles);
        var record = FirstFileRecord + (uint)slot;
        switch (shape)
        {
            case ChurnShape.Create:
                var created = FirstFileRecord + (uint)LiveFiles + (uint)change;
                batch.Add(Entry(created, NewName(change), UsnReason.FileCreate, 1));
                break;
            case ChurnShape.CreateThenDelete:
                batch.Add(Entry(record, SeedName(record), UsnReason.FileDelete, _sequences[slot]));
                _sequences[slot] = _sequences[slot] == ushort.MaxValue ? (ushort)1 : (ushort)(_sequences[slot] + 1);
                batch.Add(Entry(record, NewName(change), UsnReason.FileCreate, _sequences[slot]));
                break;
            case ChurnShape.RenameToNewNames:
                batch.Add(Entry(record, NewName(change), UsnReason.RenameNewName, 1));
                break;
            case ChurnShape.RenameBetweenTwoNames:
                var name = change / ChurningFiles % 2 == 0 ? OtherName(record) : SeedName(record);
                batch.Add(Entry(record, name, UsnReason.RenameNewName, 1));
                break;
            case ChurnShape.Modify:
                batch.Add(Entry(record, SeedName(record), UsnReason.DataExtend, 1));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown churn shape.");
        }
    }

    UsnJournalEntry Entry(uint record, string name, UsnReason reason, ushort sequenceNumber) =>
        JournalEntries.Create(record, _usn++, name, reason | UsnReason.Close, FileAttributes.Archive,
            WatchGrowthFixture.RootRow, sequenceNumber, WatchGrowthFixture.Moment);

    // Every name is 23 ASCII characters, so the pool use per name is the same across shapes.
    static string SeedName(uint record) => FormattableString.Invariant($"file-{record:D14}.tmp");

    static string OtherName(uint record) => FormattableString.Invariant($"move-{record:D14}.tmp");

    static string NewName(long change) => FormattableString.Invariant($"next-{change:D14}.tmp");

    // Real volumes repeat names, so the seed rows cycle through distinctSeedNames spellings.
    static IEnumerable<SyntheticRow> SeedRows(int liveFiles, int distinctSeedNames)
    {
        yield return new SyntheticRow(WatchGrowthFixture.RootRow, ".", WatchGrowthFixture.RootRow) { IsDirectory = true };
        for (var slot = 0; slot < liveFiles; slot++)
        {
            var name = SeedName(FirstFileRecord + (uint)(slot % distinctSeedNames));
            yield return new SyntheticRow(FirstFileRecord + (uint)slot, name, WatchGrowthFixture.RootRow)
            {
                SequenceNumber = 1
            };
        }
    }

    [GeneratedRegex("by the (\\w+) region", RegexOptions.CultureInvariant)]
    private static partial Regex RefusingRegion();

    public ValueTask DisposeAsync() => _index.DisposeAsync();
}
