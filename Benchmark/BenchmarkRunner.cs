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
        ("index-catch-up", (runner, arguments) => runner.RunIndexCatchUpAsync(arguments)),
        ("compare", (runner, arguments) => Task.FromResult(runner.RunCompare(arguments))),
        ("native-timings", (runner, arguments) => runner.RunNativeTimingsAsync(arguments)),
        ("directory-walk", (runner, arguments) => runner.RunDirectoryWalkAsync(arguments)),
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

    static bool TryParseIterationsValue(string value, out int iterations, int maximum = int.MaxValue) =>
        int.TryParse(value, CultureInfo.InvariantCulture, out iterations) &&
        iterations >= 1 && iterations <= maximum;

    static bool TryParseTrailingIterations(string[] arguments, int defaultIterations, out int iterations,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase, int maximum = int.MaxValue)
    {
        iterations = defaultIterations;
        if (arguments.Length != 2 && arguments.Length != 4)
        {
            return false;
        }

        return arguments.Length == 2 ||
               (arguments[2].Equals("--iterations", comparison) &&
                TryParseIterationsValue(arguments[3], out iterations, maximum));
    }

    static bool TryReadOptionPairs(ReadOnlySpan<string> arguments, StringComparison comparison,
        int defaultIterations, out int iterations, out Dictionary<string, string> options)
    {
        iterations = defaultIterations;
        var comparer = comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        options = new Dictionary<string, string>(arguments.Length / 2, comparer);
        if (arguments.Length % 2 != 0)
        {
            return false;
        }

        for (var index = 0; index < arguments.Length; index += 2)
        {
            if (!options.TryAdd(arguments[index], arguments[index + 1]))
            {
                return false;
            }
        }

        return !options.Remove("--iterations", out var value) ||
               TryParseIterationsValue(value, out iterations);
    }

    static bool TryTakeTextOption(Dictionary<string, string> options, string name, out string? value) =>
        !options.Remove(name, out value) || !string.IsNullOrWhiteSpace(value);

    static bool TryTakeIntOption(Dictionary<string, string> options, string name, int minimum, ref int value) =>
        !options.Remove(name, out var raw) ||
        (int.TryParse(raw, CultureInfo.InvariantCulture, out value) && value >= minimum);

    static bool TryTakeUIntOption(Dictionary<string, string> options, string name, uint minimum, uint maximum,
        ref uint value) =>
        !options.Remove(name, out var raw) ||
        (uint.TryParse(raw, CultureInfo.InvariantCulture, out value) && value >= minimum && value <= maximum);
}
