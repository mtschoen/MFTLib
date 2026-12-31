using System.Globalization;
using System.Runtime.CompilerServices;
using MFTLib;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    const int CatchUpBatchSize = 512;
    const uint CatchUpRootRow = 5;
    const uint CatchUpFirstFile = 6;
    internal static readonly UsnJournalCursor CatchUpStart = new(7, 4096);
    static readonly VolumeKey CatchUpVolume = new('T');
    static readonly DateTime CatchUpTimestamp = new(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);

    async Task<int> RunIndexCatchUpAsync(string[] arguments)
    {
        if (!TryParseCatchUpArguments(arguments, out var count, out var iterations, out var linkOptions,
                out var hardLinkShare))
        {
            await _output.WriteLineAsync(
                "Usage: Benchmark.exe index-catch-up --synthetic N [--linked-file-share S --extra-names M] [--hard-link-share H] [--iterations K] (N from 1 to 1000000)")
                .ConfigureAwait(false);
            return 1;
        }

        var directory = Directory.CreateTempSubdirectory("mftlib-index-catch-up-");
        try
        {
            var useLinkPlan = linkOptions.HasLinks || hardLinkShare is not null;
            var linkPlan = useLinkPlan ? CatchUpLinkPlan.Build(count, linkOptions, hardLinkShare ?? 0.5) : null;
            var batches = linkPlan?.Batches ?? MakeCatchUpBatches(count);
            var fixture = new CatchUpVolumeAccess(linkPlan?.BaseRecords ?? MakeCatchUpScan(count), batches,
                batches[^1].Cursor, linkPlan);
            var cold = new double[iterations];
            var replay = new double[iterations];
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                var sample = directory.CreateSubdirectory("sample");
                (cold[iteration], replay[iteration]) = await MeasureCatchUpAsync(fixture, sample.FullName)
                    .ConfigureAwait(false);
                sample.Delete(recursive: true);
            }

            await _output.WriteLineAsync(linkPlan is null
                ? FormattableString.Invariant(
                    $"{count} journal records, {batches.Length} batches, {batches.Length} hard-link records")
                : FormattableString.Invariant(
                    $"{count} journal records, {batches.Length} batches, {linkPlan.HardLinkRecords} hard-link records ({linkPlan.LinkAdds} link adds, {linkPlan.LinkRemoves} link removes)"))
                .ConfigureAwait(false);
            var initialRows = linkPlan?.InitialLiveRows ?? (uint)(count + 1);
            LogMedian("Cold index scan", cold);
            await _output.WriteLineAsync(SyntheticLinkOptions.FormatTimePerRow(Median(cold), initialRows,
                "Cold index scan time per row"));
            LogMedian("Catch-up", replay);
            var median = Median(replay);
            await _output.WriteLineAsync(SyntheticLinkOptions.FormatTimePerRow(median, (ulong)count,
                "Catch-up time per row")).ConfigureAwait(false);
            await _output.WriteLineAsync(median > 0
                ? FormattableString.Invariant($"  Catch-up throughput: {count * 1000.0 / median:F0} records/s")
                : "  Catch-up throughput: elapsed time below clock resolution").ConfigureAwait(false);
            return 0;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    static bool TryParseCatchUpArguments(string[] arguments, out int count, out int iterations,
        out SyntheticLinkOptions linkOptions, out double? hardLinkShare)
    {
        count = 0;
        iterations = 3;
        linkOptions = default;
        hardLinkShare = null;
        if (arguments.Length < 2 || !arguments[0].Equals("--synthetic", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(arguments[1], CultureInfo.InvariantCulture, out count) || count is < 1 or > 1_000_000 ||
            !TryReadOptionPairs(arguments.AsSpan(2), StringComparison.OrdinalIgnoreCase, defaultIterations: 3,
                out iterations, out var options) || iterations > 100 ||
            !SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: false, out linkOptions))
        {
            return false;
        }

        if (options.Remove("--hard-link-share", out var rawHardLinkShare))
        {
            if (!double.TryParse(rawHardLinkShare, CultureInfo.InvariantCulture, out var parsed) ||
                !double.IsFinite(parsed) || parsed is < 0.0 or > 1.0)
            {
                return false;
            }

            hardLinkShare = parsed;
        }

        return options.Count == 0;
    }

    async Task<(double Cold, double Replay)> MeasureCatchUpAsync(CatchUpVolumeAccess fixture, string directory)
    {
        // Run both ends in process over the broker's ordinary user-only pipes. The cold scan is direct:
        // it builds a new persistent index from prepared synthetic records, with an empty cache each time.
        var pipeName = BrokerFrame.CreatePipeName();
        var clock = TimeProvider.System;
        using var stop = new CancellationTokenSource();
        await using var control = BrokerPipeAccess.CreateServer(pipeName);
        Task<Stream> Connect(string name, CancellationToken token) =>
            DefaultElevatedEntryRunner.ConnectVolumePipeAsync(name, BrokerLiveness.ChannelConnectTimeout, clock, token);

        await using var hostControl = await Connect(pipeName, stop.Token).ConfigureAwait(false);
        await control.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
        var host = new JournalBrokerHost(fixture, clock, createLogFilter: () => null);
        var serving = host.ServeAsync(hostControl, Connect, null, stop.Token);
        try
        {
            await using var broker = new BrokerProcess(control, new NamedPipeBrokerPipeFactory(),
                (_, _) => throw new InvalidOperationException("The catch-up benchmark scans locally."), clock);
            var scan = new LocalMftBlockProducer(clock, volumeAccess: fixture with { Tip = CatchUpStart })
                .CreateIndexSource();
            var connected = Task.FromResult(broker);
            var watch = new BrokerIndexWatchSource(_ => connected);
            var options = CachedBlockOptionsFactory.Create(CatchUpVolume, directory, 42, ProducerKind.Mft) with
            {
                CacheDirectory = directory,
                CacheMode = CacheMode.Persistent,
                MftSource = new MftIndexSource(scan.Producer, watch)
            };
            var started = _timeProvider.GetTimestamp();
            await using var index = await FileIndex.OpenAsync(options, stop.Token).ConfigureAwait(false);
            var cold = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            started = _timeProvider.GetTimestamp();
            RequireCatchUpSuccess(await index.StartWatchingAsync(stop.Token).ConfigureAwait(false));
            RequireCatchUpSuccess(await index.WaitForCatchUpAsync(stop.Token).ConfigureAwait(false));
            var replay = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            RequireCatchUpSuccess(await index.StopWatchingAsync(stop.Token).ConfigureAwait(false));
            fixture.Verify(index);
            return (cold, replay);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await serving.ConfigureAwait(false);
        }
    }

    internal static void RequireCatchUpSuccess(RootOperationResult result)
    {
        if (result.Outcome != RootOperationOutcome.Succeeded)
        {
            throw new InvalidOperationException($"Synthetic watch returned {result.Outcome}.", result.Exception);
        }
    }

    internal static MftRecord[] MakeCatchUpScan(int count)
    {
        var records = new MftRecord[count + 1];
        records[0] = new MftRecord(CatchUpRootRow, CatchUpRootRow,
            new MftRecordFields(3, FileAttributes.Directory, sequenceNumber: 1), ".");
        for (var index = 1; index < records.Length; index++)
        {
            records[index] = new MftRecord(CatchUpRootRow + (uint)index, CatchUpRootRow,
                new MftRecordFields(1, FileAttributes.Archive, sequenceNumber: 1), $"old-{index:D7}");
        }
        return records;
    }

    internal static (UsnJournalEntry[] Entries, UsnJournalCursor Cursor)[] MakeCatchUpBatches(int count) =>
        [.. Enumerable.Range(0, count).Chunk(CatchUpBatchSize).Select(batch =>
            (batch.Select(CreateCatchUpEntry).ToArray(),
                CatchUpStart with { NextUsn = CatchUpStart.NextUsn + batch[^1] + 1 }))];

    static UsnJournalEntry CreateCatchUpEntry(int offset) => new(new UsnJournalEntryOptions
    {
        RecordNumber = CatchUpFirstFile + (uint)offset,
        ParentRecordNumber = CatchUpRootRow,
        SequenceNumber = 1,
        Usn = CatchUpStart.NextUsn + offset,
        TimestampUtc = CatchUpTimestamp,
        Reason = (offset % CatchUpBatchSize == 0 ? UsnReason.HardLinkChange : UsnReason.RenameNewName) | UsnReason.Close,
        FileAttributes = FileAttributes.Archive,
        FileName = CatchUpName(CatchUpFirstFile + offset)
    });

    static string CatchUpName(long record) => string.Create(CultureInfo.InvariantCulture, $"surviving-{record:D7}.txt");

    internal sealed record CatchUpVolumeAccess(MftRecord[] Records,
        (UsnJournalEntry[] Entries, UsnJournalCursor Cursor)[] Batches, UsnJournalCursor Tip,
        CatchUpLinkPlan? LinkPlan = null) : IVolumeAccess
    {
        public UsnJournalCursor QueryCursor(VolumeKey volume) => Tip;
        public NtfsVolumeInformation QueryVolumeInformation(VolumeKey volume) =>
            new((Records.LongLength + (LinkPlan?.InitialLinks.LongLength ?? 0L) + CatchUpRootRow) * 1024, 1024);

        public IVolumeScan OpenVolumeScan(VolumeKey volume, ParseThreadAllowance parseThreads,
            BlockWriteReporting reporting, MftScanOptions options, ulong serial, CancellationToken token) =>
            LinkPlan?.OpenScan() ?? new MftRecordSliceSource(_ => [Records]);

        public async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> WatchVolume(
            VolumeKey volume, UsnJournalCursor since, ISourceOperationReporter operation,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (since != CatchUpStart)
            {
                throw new InvalidOperationException($"Expected the synthetic start cursor, received {since}.");
            }
            foreach (var batch in Batches)
            {
                token.ThrowIfCancellationRequested();
                yield return batch;
            }
            // Stay connected until stopped so the client cannot fault at EOF immediately after CaughtUp.
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
        }

        public (UsnJournalEntry[] Entries, UsnJournalCursor Updated) ReadJournal(
            VolumeKey volume, UsnJournalCursor since, int maximumBufferReads) => throw new NotSupportedException();

        public void ReadInlineContent(VolumeKey volume, ulong serial, ReadOnlyMemory<MftRecordReadRequest> requests,
            MftRecordReadSink sink, CancellationToken token) => throw new NotSupportedException();

        public UsnJournalGrowthResult GrowUsnJournal(VolumeKey volume, long maximumSize, long allocationDelta,
            bool allowAboveMaximumRecommendedSize) => throw new NotSupportedException();

        internal void Verify(FileIndex index)
        {
            var block = (index.CurrentBlock ??
                throw new InvalidOperationException("The synthetic watch has no published index block.")).Block;
            if (new UsnJournalCursor(block.Header.UsnJournalIdentifier, block.Header.UsnNextUsn) != Tip)
            {
                throw new InvalidOperationException("The synthetic watch did not apply through its tip.");
            }

            if (LinkPlan is not null)
            {
                LinkPlan.Verify(block);
                return;
            }

            var writer = new BlockWriter(block);
            foreach (var entry in Batches.SelectMany(batch => batch.Entries))
            {
                var row = (uint)entry.RecordNumber;
                if (!writer.TryFindFileRow(row, CatchUpRootRow, CatchUpName(row), out _))
                {
                    throw new InvalidOperationException($"Journal record {entry.Usn} left an unexpected name at row {row}.");
                }
            }
        }
    }
}
