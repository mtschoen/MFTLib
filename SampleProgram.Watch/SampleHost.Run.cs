using MFTLib;
using MFTLib.Index;

namespace SampleProgram.Watch;

partial class SampleHost
{
    readonly TextWriter _output;
    readonly bool? _interactive;
    readonly Func<FileIndexOptions, FileIndexOptions> _prepareOptions;

    internal SampleHost(TextWriter output, TextReader input, TimeProvider timeProvider, bool? interactive = null,
        Func<FileIndexOptions, FileIndexOptions>? prepareOptions = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(input);
        _output = TextWriter.Synchronized(output);
        _input = input;
        _timeProvider = timeProvider;
        _interactive = interactive;
        _prepareOptions = prepareOptions ?? (options => options);
    }

    internal int Run(string[] arguments) => Run(arguments, EnumerateDrives(), RunVerb);

    // Parse, choose drives, resolve the cache directory, pass the elevation gate, then hand the finished request to
    // runVerb. The machine's drive list is read only when no drive is named, and runVerb runs only past the gate.
    internal int Run(string[] arguments, IEnumerable<WindowsVolume> availableDrives, Func<WatchArguments, int> runVerb)
    {
        if (!WatchArguments.TryParse(arguments, out var parsed, out var error))
        {
            _output.WriteLine(error);
            _output.WriteLine(WatchArguments.Usage);
            return 2;
        }

        if (!TryChooseDrives(ref parsed, availableDrives))
        {
            return 1;
        }

        if (parsed.Verb is not (WatchVerb.Scan or WatchVerb.ElevationStatus))
        {
            try
            {
                if (parsed.CacheDirectory is null)
                {
                    var localApplicationDataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    parsed = parsed with { CacheDirectory = CacheDirectoryFromLocalApplicationData(localApplicationDataDirectory) };
                }
            }
            catch (ArgumentException exception)
            {
                _output.WriteLine(exception.Message);
                return 2;
            }
        }

        return RunWithElevation(arguments, parsed.Need, () => runVerb(parsed));
    }

    int RunVerb(WatchArguments parsed) => parsed.Verb switch
    {
        WatchVerb.Cache => RunCache(parsed),
        WatchVerb.ElevationStatus => WriteElevationStatus(),
        _ => RunBroker(parsed)
    };

    int RunBroker(WatchArguments parsed)
    {
        BrokerSession session;
        try
        {
            session = CreateBrokerSession(parsed.ConnectTimeoutSeconds);
        }
        catch (Exception exception)
        {
            _output.WriteLine($"Error creating broker session: {exception.Message}");
            return 1;
        }

        // The console entry point has no synchronization context, so blocking here cannot deadlock.
        var exitCode = RunThroughBrokerAsync(parsed, session, CancellationToken.None).GetAwaiter().GetResult();
        if (exitCode == 0)
        {
            _output.WriteLine($"Completed at {_timeProvider.GetUtcNow():u}");
        }

        return exitCode;
    }
}
