using System.ComponentModel;
using System.Globalization;
using MFTLib;
using MFTLib.Index;
using static Benchmark.MftEnumerationScenario;

namespace Benchmark;

public partial class BenchmarkRunner
{
    const string MftEnumerationUsage =
        "Usage: Benchmark.exe mft-enumeration [--synthetic N|--dump path] [--linked-file-share S --extra-names M] [--seed U] [--exact-many-records N] [--iterations K] [--out report.txt]";

    const uint DefaultMftEnumerationRecords = 1_000_000;

    readonly record struct MftEnumerationArguments(
        uint Records,
        string? DumpPath,
        int Iterations,
        string? OutputPath,
        uint ExactManyRecords,
        SyntheticLinkOptions LinkOptions);

    async Task<int> RunMftEnumerationAsync(string[] arguments)
    {
        if (!TryParseMftEnumerationArguments(arguments, out var parsed))
        {
            await _output.WriteLineAsync(MftEnumerationUsage).ConfigureAwait(false);
            return 1;
        }

        var records = parsed.Records;
        var dumpPath = parsed.DumpPath;
        var iterations = parsed.Iterations;
        var outputPath = parsed.OutputPath;
        var exactManyRecords = parsed.ExactManyRecords;
        var linkOptions = parsed.LinkOptions;

        var report = new ReportWriter(_output);
        DirectoryInfo? temporary = null;
        DirectoryInfo? ownInputs = null;
        try
        {
            var inputDescription = "saved dump";
            if (dumpPath is null)
            {
                temporary = Directory.CreateTempSubdirectory("mftlib-mft-enumeration-");
                var syntheticPath = Path.Combine(temporary.FullName, "synthetic.mft");
                var nativeOptions = linkOptions.ToMftSyntheticOptions();
                await Task.Run(() => MftVolume.GenerateSyntheticMFT(syntheticPath, records, options: nativeOptions))
                    .ConfigureAwait(false);
                dumpPath = syntheticPath;
                inputDescription = "synthetic dump from the native bulk generator";
            }

            LogSystemInfo(report.Log);
            await MeasureMftEnumerationAsync(Path.GetFullPath(dumpPath), inputDescription, iterations, report.Log)
                .ConfigureAwait(false);
            ownInputs = Directory.CreateTempSubdirectory("mftlib-mft-enumeration-shapes-");
            await MeasureMftEnumerationOwnInputsAsync(ownInputs.FullName, exactManyRecords, linkOptions, iterations,
                report.Log).ConfigureAwait(false);
            await report.SaveAsync(outputPath).ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException
                                              or InvalidOperationException or UnauthorizedAccessException
                                              or PlatformNotSupportedException or Win32Exception)
        {
            await _output.WriteLineAsync($"Error: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
        finally
        {
            temporary?.Delete(recursive: true);
            ownInputs?.Delete(recursive: true);
        }
    }

    static bool TryParseMftEnumerationArguments(string[] arguments, out MftEnumerationArguments parsed)
    {
        parsed = default;
        var records = DefaultMftEnumerationRecords;
        var exactManyRecords = DefaultExactManyRecords;
        if (!TryReadOptionPairs(arguments, StringComparison.OrdinalIgnoreCase, defaultIterations: 5,
                out var iterations, out var options))
        {
            return false;
        }

        var hasSynthetic = options.ContainsKey("--synthetic");
        if (!TryTakeUIntOption(options, "--synthetic", MinimumSyntheticRecords, 10_000_000, ref records) ||
            !TryTakeUIntOption(options, "--exact-many-records", MinimumSyntheticRecords, 10_000_000, ref exactManyRecords) ||
            !TryTakeTextOption(options, "--dump", out var dumpPath) ||
            !TryTakeTextOption(options, "--out", out var outputPath) ||
            !SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: true, out var linkOptions) ||
            options.Count != 0 ||
            // A run reads exactly one input: the generated synthetic dump or the caller's saved dump.
            (hasSynthetic && dumpPath is not null) ||
            (dumpPath is not null && !linkOptions.IsDefault))
        {
            return false;
        }

        parsed = new MftEnumerationArguments(records, dumpPath, iterations, outputPath, exactManyRecords, linkOptions);
        return true;
    }

    Task MeasureMftEnumerationAsync(string dumpPath, string inputDescription, int iterations,
        Action<string> log)
    {
        ulong examined;
        uint recordSize;
        using (var input = MftDumpInput.Open(dumpPath))
        {
            recordSize = input.RecordSize;
            examined = (ulong)input.LengthBytes / recordSize;
        }

        log($"Input: {inputDescription} '{Path.GetFileName(dumpPath)}': {examined} records of {recordSize} bytes");
        log($"Queries: exact \"{MftEnumerationExactName}\", substring \"{MftEnumerationSubstringName}\" (case-insensitive, live rows)");
        log($"Runs: one untimed warm-up, then the median of {iterations}; each run opens a fresh index over the dump source (never cached)");
        log("Timing: scan is FileIndex.OpenAsync until the root is Ready; row passes run on that open index; disposal is not timed");
        log("Records per second: MFT records examined for the scan; index slots covered for row passes (exact matching reads name postings)");
        return MeasureMftEnumerationScenariosAsync(dumpPath, MftEnumerationScenarios, iterations, examined, log);
    }

    /// <summary>
    ///     Times each scenario on a fresh index per run, then measures each in its own process, then prints one block
    ///     per scenario. A scenario named <see cref="MftEnumerationScan" /> times the open itself.
    /// </summary>
    async Task MeasureMftEnumerationScenariosAsync(string dumpPath, string[] scenarios, int iterations,
        ulong examined, Action<string> log)
    {
        var timesScan = scenarios[0] == MftEnumerationScan;
        var samples = scenarios.Select(_ => new double[iterations]).ToArray();
        var results = new MftEnumerationPassResult[scenarios.Length];
        uint slots = 0;
        uint liveRows = 0;
        uint liveFiles = 0;
        for (var iteration = -1; iteration < iterations; iteration++)
        {
            var started = _timeProvider.GetTimestamp();
            await using var index = await OpenMftEnumerationIndexAsync(dumpPath).ConfigureAwait(false);
            if (timesScan)
            {
                RecordPipelineSample(samples[0], iteration, started);
            }

            (slots, liveRows, liveFiles) = MftEnumerationRowCounts(index);
            var passes = MftEnumerationPasses.Prepare(index);
            for (var scenario = timesScan ? 1 : 0; scenario < scenarios.Length; scenario++)
            {
                started = _timeProvider.GetTimestamp();
                results[scenario] = passes.Run(scenarios[scenario]);
                RecordPipelineSample(samples[scenario], iteration, started);
            }
        }

        var memory = new Dictionary<string, ScenarioMemoryResult>(scenarios.Length);
        foreach (var scenario in scenarios)
        {
            memory[scenario] = await _measureMemory(new ScenarioMemoryRequest(scenario, dumpPath, iterations))
                .ConfigureAwait(false);
        }

        foreach (var (name, scenarioSamples, result) in scenarios.Zip(samples, results))
        {
            var median = Median(scenarioSamples);
            var covered = name == MftEnumerationScan ? examined : slots * CallsPerSample(name);
            log($"--- {name} ---");
            var suffix = name == MftEnumerationScan
                ? $"; Slots: {slots}; Live rows: {liveRows}"
                : MftEnumerationResultSuffix(name, result);
            log(string.Create(CultureInfo.InvariantCulture, $"  Median: {median:F3} ms; Records: {covered}{suffix}"));
            log(RecordsPerSecond(covered, median));
            if (name == MftEnumerationScan)
            {
                log($"  Live files: {liveFiles}");
                log(SyntheticLinkOptions.FormatTimePerRow(median, liveRows));
            }
            else
            {
                var measuredRows = (ulong)Math.Max(0, result.Count) * CallsPerSample(name);
                log(SyntheticLinkOptions.FormatTimePerRow(median, measuredRows));
            }

            PrintMemory(memory[name], log);
        }
    }

    static uint CallsPerSample(string scenario) => scenario.StartsWith("mft-enumeration-small-index-", StringComparison.Ordinal)
        ? MftEnumerationPasses.SmallIndexCallsPerSample
        : 1;

    static string MftEnumerationResultSuffix(string scenario, MftEnumerationPassResult result)
    {
        if (IsMftEnumerationRowPass(scenario))
        {
            return $"; Rows: {result.Count}; Name checksum: {result.Checksum}";
        }

        var suffix = $"; Matches: {result.Count}";
        return scenario == MftEnumerationExactMany
            ? suffix + $"; Above {MftEnumerationParallelCandidateThreshold} (parallel candidate path): {(result.Count > MftEnumerationParallelCandidateThreshold ? "yes" : "no")}"
            : suffix;
    }

    static string RecordsPerSecond(ulong records, double medianMilliseconds) => medianMilliseconds > 0
        ? string.Create(CultureInfo.InvariantCulture, $"  Records per second: {records / (medianMilliseconds / 1000):F0}")
        : "  Records per second: unavailable (median is zero)";

    /// <summary>
    ///     Opens the index a consumer gets for a saved volume: a dump source, which the library scans in full and
    ///     never caches. A root that does not reach Ready fails the run with the library's reason.
    /// </summary>
    static async Task<FileIndex> OpenMftEnumerationIndexAsync(string dumpPath)
    {
        var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            MftSource = MftIndexSources.FromMftDumpFile(dumpPath, 'T')
        }, CancellationToken.None).ConfigureAwait(false);
        var status = index.Status;
        if (status.State == RootState.Ready)
        {
            return index;
        }

        await index.DisposeAsync().ConfigureAwait(false);
        var reason = status.Failure is { } failure ? $" ({failure.Message})" : "";
        throw new InvalidOperationException($"Root {status.Root}: {status.State}{reason}.");
    }

    /// <summary>The index's row slots (record numbers up to the highest one in use) and how many hold live rows.</summary>
    static (uint Slots, uint LiveRows, uint LiveFiles) MftEnumerationRowCounts(FileIndex index)
    {
        using var borrow = index.BorrowCurrentSnapshot();
        var header = borrow.Pinned?.Block.Header
                     ?? throw new InvalidOperationException("The scanned index has no snapshot.");
        var (liveRows, liveFiles) = BlockHeader.ReadLiveCounts(in header);
        return (header.RowCount, liveRows, liveFiles);
    }

    static async Task<ScenarioMemoryResult> MeasureMftEnumerationMemoryAsync(
        ScenarioMemoryRequest request, ScenarioMemoryCapture capture)
    {
        if (!IsMftEnumerationScenario(request.Scenario) || request.Index is not null || request.Rows != 0 ||
            !File.Exists(request.InputPath))
        {
            throw new ArgumentException("Invalid MFT enumeration memory request.");
        }

        if (request.Scenario == MftEnumerationScan)
        {
            for (long iteration = 0; iteration <= request.Iterations; iteration++)
            {
                await using var scanned = await OpenMftEnumerationIndexAsync(request.InputPath).ConfigureAwait(false);
                capture.Sample();
            }

            return await capture.FinishAsync().ConfigureAwait(false);
        }

        await using var index = await OpenMftEnumerationIndexAsync(request.InputPath).ConfigureAwait(false);
        var passes = MftEnumerationPasses.Prepare(index);
        for (long iteration = 0; iteration <= request.Iterations; iteration++)
        {
            passes.Run(request.Scenario);
            capture.Sample();
        }

        return await capture.FinishAsync().ConfigureAwait(false);
    }
}
