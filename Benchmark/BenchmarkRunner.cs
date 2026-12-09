using System.Globalization;

namespace Benchmark;

public partial class BenchmarkRunner
{
    readonly TextWriter _output;
    readonly TimeProvider _timeProvider;
    readonly Func<ScenarioMemoryRequest, Task<ScenarioMemoryResult>> _measureMemory;

    public BenchmarkRunner(TextWriter output, TimeProvider timeProvider)
        : this(output, timeProvider, request => ScenarioMemoryProcess.MeasureAsync(request))
    {
    }

    internal BenchmarkRunner(TextWriter output, TimeProvider timeProvider,
        Func<ScenarioMemoryRequest, Task<ScenarioMemoryResult>> measureMemory)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(measureMemory);
        _output = TextWriter.Synchronized(output);
        _timeProvider = timeProvider;
        _measureMemory = measureMemory;
    }

    static readonly (string Name, Func<BenchmarkRunner, string[], Task<int>> Handler)[] Verbs =
    [
        ("index", (runner, arguments) => runner.RunIndexAsync(arguments)),
        ("index-storage", (runner, arguments) => runner.RunIndexStorageAsync(arguments)),
        ("index-pipeline", (runner, arguments) => runner.RunIndexPipelineAsync(arguments)),
        ("index-write", (runner, arguments) => runner.RunIndexWriteAsync(arguments)),
        ("index-growth", (runner, arguments) => runner.RunIndexGrowthAsync(arguments)),
        ("compare", (runner, arguments) => Task.FromResult(runner.RunCompare(arguments))),
        ("native-timings", (runner, arguments) => runner.RunNativeTimingsAsync(arguments)),
        ("enumeration-walk", (runner, arguments) => runner.RunEnumerationWalkAsync(arguments)),
        ("mft-enumeration", (runner, arguments) => runner.RunMftEnumerationAsync(arguments)),
    ];

    public async Task<int> RunAsync(string[] arguments)
    {
        if (arguments.Length > 0)
        {
            foreach (var (name, handler) in Verbs)
            {
                if (arguments[0].Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return await handler(this, arguments[1..]).ConfigureAwait(false);
                }
            }
        }

        await _output.WriteLineAsync($"Usage: Benchmark.exe <{string.Join('|', Verbs.Select(verb => verb.Name))}> ...");
        return 1;
    }

    static bool TryParseTrailingIterations(string[] arguments, int defaultIterations, out int iterations)
    {
        iterations = defaultIterations;
        if (arguments.Length != 2 && arguments.Length != 4)
        {
            return false;
        }

        return arguments.Length == 2 ||
               (arguments[2].Equals("--iterations", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(arguments[3], CultureInfo.InvariantCulture, out iterations) && iterations > 0);
    }
}
