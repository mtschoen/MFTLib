using MFTLib;
using static Benchmark.MftEnumerationScenario;

namespace Benchmark;

// The mft-enumeration scenarios that need an input shape of their own: they always read generated dumps and never
// the caller's saved dump, so a run over a saved volume still reports every shape.
public partial class BenchmarkRunner
{
    /// <summary>
    ///     Measures the exact-name search whose match count exceeds the parallel candidate threshold, then the
    ///     small-index searches and row passes around the serial threshold. Each dump is deleted after its blocks.
    /// </summary>
    async Task MeasureMftEnumerationOwnInputsAsync(string directory, uint exactManyRecords,
        SyntheticLinkOptions linkOptions, int iterations, Action<string> log)
    {
        log($"Own inputs: generated dumps whatever the command input; exact-many reads {exactManyRecords} records " +
            $"(\"{MftEnumerationExactManyName}\" needs about 2000000 for more than {MftEnumerationParallelCandidateThreshold} matches)");
        log($"Small-index: median of {iterations} samples of {MftEnumerationPasses.SmallIndexCallsPerSample} consecutive calls; " +
            "dump record counts " + string.Join(", ", MftEnumerationSmallIndexRecords) + "; the blocks report the real slots");
        await MeasureMftEnumerationOwnInputAsync(Path.Combine(directory, "exact-many.mft"), exactManyRecords,
            linkOptions, [MftEnumerationExactMany], iterations, log).ConfigureAwait(false);
        foreach (var records in MftEnumerationSmallIndexRecords)
        {
            await MeasureMftEnumerationOwnInputAsync(Path.Combine(directory, $"small-{records}.mft"), records,
                default,
                [
                    SmallIndexScenario(MftEnumerationSmallIndexSearchPrefix, records),
                    SmallIndexScenario(MftEnumerationSmallIndexRowsPrefix, records)
                ], iterations, log).ConfigureAwait(false);
        }
    }

    async Task MeasureMftEnumerationOwnInputAsync(string dumpPath, uint records, SyntheticLinkOptions linkOptions,
        string[] scenarios, int iterations, Action<string> log)
    {
        var nativeOptions = linkOptions.ToMftSyntheticOptions();
        await Task.Run(() => MftVolume.GenerateSyntheticMFT(dumpPath, records, options: nativeOptions))
            .ConfigureAwait(false);
        try
        {
            log($"Input: synthetic dump '{Path.GetFileName(dumpPath)}': {records} records");
            await MeasureMftEnumerationScenariosAsync(dumpPath, scenarios, iterations, records, log)
                .ConfigureAwait(false);
        }
        finally
        {
            File.Delete(dumpPath);
        }
    }
}
