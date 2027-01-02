using System.ComponentModel;
using System.Globalization;
using MFTLib;

namespace Benchmark;

public partial class BenchmarkRunner
{
    const string NativeTimingsUsage =
        "Usage: Benchmark.exe native-timings <--synthetic N|--dump path> [--linked-file-share S --extra-names M] [--seed U] [--iterations K]";

    const uint MinimumSyntheticRecords = 16;

    async Task<int> RunNativeTimingsAsync(string[] arguments)
    {
        if (!TryParseNativeTimingsArguments(arguments, out var records, out var dumpPath, out var iterations,
                out var linkOptions))
        {
            await _output.WriteLineAsync(NativeTimingsUsage).ConfigureAwait(false);
            return 1;
        }

        string? directory = null;
        try
        {
            if (dumpPath is null)
            {
                directory = Path.Combine(Path.GetTempPath(), $"mftlib-native-timings-{Guid.NewGuid():N}");
                Directory.CreateDirectory(directory);
                dumpPath = Path.Combine(directory, "synthetic.mft");
                var syntheticPath = dumpPath;
                var nativeOptions = linkOptions.ToMftSyntheticOptions();
                await Task.Run(() => MftVolume.GenerateSyntheticMFT(syntheticPath, records, options: nativeOptions))
                    .ConfigureAwait(false);
            }

            LogSystemInfo(_output.WriteLine);
            PrintNativeTimings(dumpPath, iterations, _output.WriteLine);
            var memory = await _measureMemory(
                    new ScenarioMemoryRequest("native-parse-timings", Path.GetFullPath(dumpPath), iterations))
                .ConfigureAwait(false);
            PrintMemory(memory, _output.WriteLine);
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
            if (directory is not null)
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    static bool TryParseNativeTimingsArguments(string[] arguments, out uint records, out string? dumpPath,
        out int iterations, out SyntheticLinkOptions linkOptions)
    {
        records = 0;
        dumpPath = null;
        iterations = 3;
        linkOptions = default;
        if (arguments.Length < 2 || !TryReadOptionPairs(arguments, StringComparison.OrdinalIgnoreCase,
                defaultIterations: 3, out iterations, out var options))
        {
            return false;
        }

        var hasDump = options.ContainsKey("--dump");
        var hasSynthetic = options.ContainsKey("--synthetic");
        if (hasDump == hasSynthetic || !TryTakeTextOption(options, "--dump", out dumpPath) ||
            !TryTakeUIntOption(options, "--synthetic", MinimumSyntheticRecords, 10_000_000, ref records) ||
            !SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: true, out linkOptions) ||
            options.Count != 0)
        {
            return false;
        }

        return dumpPath is null || linkOptions.IsDefault;
    }

    // The native parse reads the next chunk while it fixes up and parses the current one, so the phases overlap:
    // the total bounds each phase and is shorter than their sum.
    static void PrintNativeTimings(string dumpPath, int iterations, Action<string> log)
    {
        using var input = MftDumpInput.Open(dumpPath);
        var samples = new List<MftParseTimings>(iterations);
        ulong totalRecords = 0;
        ulong baseEntries = 0;
        ulong linkEntries = 0;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            baseEntries = 0;
            linkEntries = 0;
            using var stream = input.OpenSliceStream(progress: null, parseThreads: null, CancellationToken.None);
            foreach (var slice in stream.Slices())
            {
                baseEntries += (ulong)slice.EntryCount;
                linkEntries += (ulong)slice.LinkCount;
                slice.Return();
            }

            stream.Finish();
            samples.Add(stream.Timings);
            totalRecords = stream.TotalRecords;
        }

        var returnedRows = baseEntries + linkEntries;
        var io = Median(samples.Select(timings => timings.NativeIo));
        var fixup = Median(samples.Select(timings => timings.NativeFixup));
        var parse = Median(samples.Select(timings => timings.NativeParse));
        var total = Median(samples.Select(timings => timings.NativeTotal));
        log("--- native-parse-timings ---");
        log("  Parse path: streaming (OpenSliceStream)");
        log(string.Create(CultureInfo.InvariantCulture, $"  Median: {total.TotalMilliseconds:F3} ms"));
        log($"  Records: {totalRecords} examined, {returnedRows} returned (median of {iterations} runs)");
        log($"  Streamed rows: {baseEntries} base, {linkEntries} links");
        log(SyntheticLinkOptions.FormatTimePerRow(total.TotalMilliseconds, returnedRows));
        log(Phase("Native I/O", io, total));
        log(Phase("Native fixup", fixup, total));
        log(Phase("Native parse", parse, total));
        log(Phase("Native total", total, total));
        log($"  Bound: {DescribeDominantStage(io, fixup, parse)}");
        log("  Note: the read is a buffered read, so a warm page cache makes it faster than the disk.");
    }

    internal static string DescribeDominantStage(TimeSpan io, TimeSpan fixup, TimeSpan parse) =>
        io > fixup + parse ? "the read (I/O) stage dominates" : "the parse (CPU) stage dominates";

    static string Phase(string label, TimeSpan duration, TimeSpan total)
    {
        var share = total > TimeSpan.Zero ? 100.0 * duration / total : 0.0;
        return string.Create(CultureInfo.InvariantCulture,
            $"  {label + ":",-14}{duration.TotalMilliseconds,10:F3} ms ({share,5:F1}% of total)");
    }
}
