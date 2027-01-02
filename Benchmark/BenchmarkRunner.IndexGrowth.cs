using System.Globalization;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    async Task<int> RunIndexGrowthAsync(string[] arguments)
    {
        if (!TryParseGrowthArguments(arguments, out var rows, out var iterations, out var linkOptions))
        {
            await _output.WriteLineAsync(
                $"Usage: Benchmark.exe index-growth --synthetic N [--linked-file-share S --extra-names M] [--iterations K] (N from {GrowthSyntheticVolume.MinimumRows} to 20000000)")
                .ConfigureAwait(false);
            return 1;
        }

        var directory = Directory.CreateTempSubdirectory("mftlib-index-growth-");
        try
        {
            var volume = new GrowthSyntheticVolume(rows, linkOptions);
            LogSystemInfo(_output.WriteLine);
            LogGrowthVolume(volume);
            var basePath = Path.Combine(Directory.CreateDirectory(Path.Combine(directory.FullName, "base")).FullName,
                BlockFile.BlockFileName(GrowthSyntheticVolume.Volume, 0));
            volume.Write(basePath);
            var targetPath = Path.Combine(directory.FullName, "replacement.mlix");
            using (var source = BlockFile.Open(basePath, 0, out var validation) ??
                                throw new InvalidOperationException($"The synthetic growth block did not open: {validation}."))
            {
                var liveRows = source.Header.LiveRowCount;
                LogPhases("growth-verbatim", MeasureGrowths(source, targetPath, false, iterations), liveRows);
                LogPhases("growth-links", MeasureGrowths(source, targetPath, false, iterations, WriteRefusal.Links),
                    liveRows);
            }

            await MeasureMixAsync(volume, basePath, WorkDirectory(directory, "mix"), targetPath, iterations)
                .ConfigureAwait(false);
            var bursts = new List<BurstResult>();
            for (var iteration = 0; iteration < iterations; iteration++)
            {
                await using var session = await GrowthSession.OpenAsync(basePath,
                    WorkDirectory(directory, $"burst-{iteration}"), _timeProvider).ConfigureAwait(false);
                bursts.Add(await session.ApplyAsync(volume.BurstBatches(volume.Capacities.SlotCapacity))
                    .ConfigureAwait(false));
            }

            LogBurst("growth-burst", "Creates", bursts);
            if (linkOptions.HasLinks)
            {
                var linkBursts = new List<BurstResult>();
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    await using var session = await GrowthSession.OpenAsync(basePath,
                        WorkDirectory(directory, $"link-burst-{iteration}"), _timeProvider).ConfigureAwait(false);
                    // The growth lands in the first link batch, so an unmeasured apply absorbs the session's first-use cost.
                    await session.ApplyAsync(volume.LinkBurstWarmUpBatches()).ConfigureAwait(false);
                    linkBursts.Add(await session.ApplyAsync(volume.LinkBurstBatches()).ConfigureAwait(false));
                }

                LogBurst("growth-links-burst", "Link adds", linkBursts);
            }

            var zeroVolume = new GrowthSyntheticVolume(rows);
            var zeroPath = Path.Combine(WorkDirectory(directory, "zero-link"),
                BlockFile.BlockFileName(GrowthSyntheticVolume.Volume, 0));
            zeroVolume.Write(zeroPath);
            await MeasureLinkLifecycleAsync(zeroPath, directory, iterations).ConfigureAwait(false);
            return 0;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    async Task MeasureLinkLifecycleAsync(string basePath, DirectoryInfo directory,
        int iterations)
    {
        var firstLink = new List<BurstResult>();
        var churn = new List<BurstResult>();
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            await using (var session = await GrowthSession.OpenAsync(basePath,
                WorkDirectory(directory, $"first-link-{iteration}"), _timeProvider).ConfigureAwait(false))
            {
                firstLink.Add(await session.ApplyAsync(GrowthSyntheticVolume.FirstLinkBatches()).ConfigureAwait(false));
            }
            await using (var session = await GrowthSession.OpenAsync(basePath,
                WorkDirectory(directory, $"link-churn-{iteration}"), _timeProvider).ConfigureAwait(false))
            {
                churn.Add(await session.ApplyAsync(GrowthSyntheticVolume.LinkChurnBatches()).ConfigureAwait(false));
            }
        }

        await _output.WriteLineAsync("--- growth-first-link ---");
        await _output.WriteLineAsync("  Initial link capacity: 0");
        LogLinkGrowths(firstLink, firstLinkOnly: true);
        await _output.WriteLineAsync($"  Link rows: {firstLink[0].FinalLiveLinkRows}; reused link slots: {firstLink[0].LinkSlotReuses}");
        await _output.WriteLineAsync("--- growth-link-churn ---");
        await _output.WriteLineAsync("  Changes: 205000 link adds and removes");
        LogLinkGrowths(churn, firstLinkOnly: false);
    }

    void LogLinkGrowths(List<BurstResult> runs, bool firstLinkOnly)
    {
        var first = runs[0];
        _output.WriteLine($"  Growths: {first.Growths.Length}");
        _output.WriteLine($"  Bytes copied: {first.BytesCopied}");
        LogMedian(firstLinkOnly ? "Copy pause" : "Total copy pause",
            runs.Select(run => run.Growths.Sum(growth => growth.CopyMilliseconds)));
        if (!firstLinkOnly)
        {
            _output.WriteLine($"  Capacity exhausted: {(first.CapacityExhausted ? "yes" : "no")}");
            _output.WriteLine($"  Reused link slots: {first.LinkSlotReuses}");
            _output.WriteLine($"  Final link capacity: {first.Final.LinkCapacity}; live link rows: {first.FinalLiveLinkRows}");
        }
    }

    static string WorkDirectory(DirectoryInfo directory, string name) =>
        Directory.CreateDirectory(Path.Combine(directory.FullName, name)).FullName;

    /// <summary>
    ///     Fills the delta of a copy of the block with the measured mix through the journal path, then times a compacting
    ///     and a verbatim delta growth of the same source.
    /// </summary>
    async Task MeasureMixAsync(GrowthSyntheticVolume volume, string basePath, string workDirectory, string targetPath,
        int iterations)
    {
        await using var session = await GrowthSession.OpenAsync(basePath, workDirectory, _timeProvider).ConfigureAwait(false);
        var mix = await session.ApplyAsync(volume.MixBatches()).ConfigureAwait(false);
        if (mix.Growths.Length != 0 || mix.FinalDeltaEntries != volume.Capacities.DeltaCapacity)
        {
            throw new InvalidOperationException(FormattableString.Invariant(
                $"The measured mix should fill the delta exactly: {mix.Growths.Length} growths, {mix.FinalDeltaEntries} of {volume.Capacities.DeltaCapacity} delta entries."));
        }

        await _output.WriteLineAsync(FormattableString.Invariant(
            $"Mix: {mix.Changes} name changes through the journal path, half creating a file under a new name on reused headroom records, half renaming a file to an existing name; the delta is full"));
        var liveRows = session.Block.Header.LiveRowCount;
        LogPhases("growth-compacting", MeasureGrowths(session.Block, targetPath, true, iterations), liveRows);
        LogPhases("growth-mix-verbatim", MeasureGrowths(session.Block, targetPath, false, iterations), liveRows);
    }

    /// <summary>One untimed warm-up growth, then <paramref name="iterations" /> measured ones.</summary>
    List<GrowthPhaseTimings> MeasureGrowths(BlockFile source, string targetPath, bool compacting, int iterations,
        WriteRefusal refusal = WriteRefusal.Delta)
    {
        GrowthCopyPhases.Measure(source, targetPath, compacting, _timeProvider, refusal);
        return [.. Enumerable.Range(0, iterations)
            .Select(_ => GrowthCopyPhases.Measure(source, targetPath, compacting, _timeProvider, refusal))];
    }

    void LogGrowthVolume(GrowthSyntheticVolume volume)
    {
        var capacities = volume.Capacities;
        _output.WriteLine(FormattableString.Invariant(
            $"Synthetic block: {volume.Rows} rows, {volume.DistinctNames} distinct file names; {capacities.SlotCapacity} slots, {capacities.NameEntryCapacity} name entries, {capacities.NamePoolCapacity} name-pool bytes, {capacities.DeltaCapacity} delta entries"));
        _output.WriteLine(FormattableString.Invariant(
            $"Link region: {volume.LinkRows} link rows, {capacities.LinkCapacity} link capacity; {volume.InitialLiveRows} initial live rows"));
        _output.WriteLine(FormattableString.Invariant(
            $"Thresholds: compact at unused names >= 1/{WatchGrowthPlan.UnusedNameShareDenominator} of stored; double a name region above 1/{WatchGrowthPlan.FullNameRegionShareDenominator} full"));
        _output.WriteLine("Each growth is one delta growth composed from the copier's phases; one warm-up, then the median (minimum; maximum) of the runs");
    }

    void LogPhases(string label, List<GrowthPhaseTimings> runs, uint liveRows)
    {
        var names = runs[0].Names;
        _output.WriteLine($"--- {label} ---");
        _output.WriteLine(FormattableString.Invariant(
            $"  Source names: {names.StoredEntries} stored, {names.ReferencedEntries} referenced, {names.UnusedEntries} unused ({Share(names.UnusedEntries, names.StoredEntries)}); pool bytes {names.StoredPoolBytes}, {names.CompactedPoolBytes} compacted"));
        _output.WriteLine($"  Default plan compacts this delta growth: {(runs[0].PlanCompacts ? "yes" : "no")}");
        LogMedian("Reference count", runs.Select(run => run.Count));
        LogMedian("Create replacement", runs.Select(run => run.Create));
        LogMedian("Copy rows", runs.Select(run => run.CopyRows));
        LogMedian("Copy names", runs.Select(run => run.CopyNames));
        LogMedian("Carry header", runs.Select(run => run.CarryHeader));
        LogMedian("Posting build", runs.Select(run => run.PostingBuild));
        var pauseSamples = runs.Select(run => run.Pause).ToArray();
        LogMedian("Pause", pauseSamples);
        _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(Median(pauseSamples), liveRows));
        LogMedian("Flush (off the pause)", runs.Select(run => run.Flush));
        if (runs[0].BucketRebuild is not null)
        {
            LogMedian("Bucket rebuild (replaces the bucket copy when the entry capacity changes)",
                runs.Select(run => run.BucketRebuild).OfType<double>());
        }

        _output.WriteLine($"  Bytes written: {runs[0].BytesWritten}");
    }

    void LogBurst(string label, string operationLabel, List<BurstResult> bursts)
    {
        var first = bursts[0];
        _output.WriteLine($"--- {label} ---");
        _output.WriteLine(FormattableString.Invariant(
            $"  {operationLabel}: {first.Changes} through the journal path{(operationLabel == "Creates" ? " over the slot headroom, every other one under a new name" : "")}"));
        _output.WriteLine(FormattableString.Invariant(
            $"  Growths: {first.Growths.Length}; bytes copied: {first.BytesCopied}; bytes copied per name change: {(double)first.BytesCopied / first.Changes:F1}"));
        foreach (var line in first.GrowthLines)
        {
            _output.WriteLine($"  {DescribeGrowth(line)}");
        }

        if (first.BatchPauses.Length == first.Growths.Length)
        {
            foreach (var growth in Enumerable.Range(0, first.Growths.Length))
            {
                LogMedian($"Growth {growth + 1} pause", bursts.Select(burst => burst.BatchPauses[growth]));
                LogMedian($"Growth {growth + 1} copy and posting build",
                    bursts.Select(burst => burst.Growths[growth].CopyMilliseconds));
                LogMedian($"Growth {growth + 1} renames and publication",
                    bursts.Select(burst => burst.Growths[growth].PublishMilliseconds));
            }
        }

        var final = first.Final;
        _output.WriteLine(FormattableString.Invariant(
            $"  Final: {final.SlotCapacity} slots, {final.NameEntryCapacity} name entries, {final.NamePoolCapacity} name-pool bytes, {final.DeltaCapacity} delta entries; capacity exhausted: {(first.CapacityExhausted ? "yes" : "no")}"));
        var totalPauses = bursts.Select(burst => burst.PauseMilliseconds).ToArray();
        LogMedian("Total pause (growing batches beyond the median plain batch)", totalPauses);
        // Only a create adds a row; the link burst's few adds would divide one whole-block copy into a meaningless figure.
        if (operationLabel == "Creates")
        {
            _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(Median(totalPauses), (ulong)Math.Max(1, first.Changes)));
        }
    }

    /// <summary>The part of a growth diagnostics line after the block path: the refused region, any compaction and the new capacities.</summary>
    internal static string DescribeGrowth(string line)
    {
        var start = line.IndexOf("': ", StringComparison.Ordinal);
        var end = line.IndexOf(". Retired", StringComparison.Ordinal);
        return start < 0 || end < start ? line : line[(start + 3)..end];
    }

    void LogMedian(string label, IEnumerable<double> samples)
    {
        var values = samples.ToArray();
        var median = Median(values);
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  {label} median: {median:F3} ms (minimum {values.Min():F3}; maximum {values.Max():F3}; n={values.Length})"));
    }

    static string Share(uint part, uint whole) =>
        whole == 0 ? "none stored" : string.Create(CultureInfo.InvariantCulture, $"{100.0 * part / whole:F1}%");

    static bool TryParseGrowthArguments(string[] arguments, out uint rows, out int iterations,
        out SyntheticLinkOptions linkOptions)
    {
        rows = 0;
        iterations = 3;
        linkOptions = default;
        return arguments.Length >= 2 &&
               arguments[0] == "--synthetic" &&
               uint.TryParse(arguments[1], CultureInfo.InvariantCulture, out rows) &&
               rows is >= GrowthSyntheticVolume.MinimumRows and <= 20_000_000 &&
               TryReadOptionPairs(arguments.AsSpan(2), StringComparison.Ordinal, defaultIterations: 3,
                   out iterations, out var options) &&
               iterations <= 100 &&
               SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: false, out linkOptions) &&
               options.Count == 0;
    }
}
