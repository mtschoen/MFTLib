#if !SAMPLE_WATCH
#if VOLUME_ACCURACY
namespace VolumeAccuracy;
#else
namespace SampleProgram.Direct;
#endif

// The self-elevating run shared by Direct and VolumeAccuracy; Watch elevates through its broker instead.
enum ElevationNeed { None, SelfElevate }

partial class SampleHost
{
#if VOLUME_ACCURACY
    const string SelfElevationReason = "VolumeAccuracy relaunches itself elevated.";
#else
    const string SelfElevationReason = "SampleProgram relaunches itself elevated.";
#endif

    internal Func<IReadOnlyList<string>, TimeSpan, bool> _tryRunElevated = Elevation.TryRunElevated;

    int RunWithOutputLog(Func<int> run)
    {
        var previous = _output;
        using var log = new StreamWriter(OutputLogPath, append: false);
        _output = TextWriter.Synchronized(log);
        _outputRedirectedToFile = true;
        try
        {
            return run();
        }
        catch (Exception exception)
        {
            WriteFailure("Error: ", exception);
            return 1;
        }
        finally
        {
            _output = previous;
        }
    }

    internal int RunWithElevation(string[] arguments, ElevationNeed need, Func<int> run)
    {
        if (need is ElevationNeed.None)
        {
            return run();
        }

        if (_isElevated())
        {
            return RunWithOutputLog(run);
        }

        if (IsUnattended())
        {
            return SkipElevationUnattended(arguments);
        }

        _output.WriteLine("Not running as administrator. Attempting to self-elevate...");
        if (_canSelfElevate() && ConfirmElevation(arguments, SelfElevationReason))
        {
            _output.WriteLine($"The elevated run writes its output to {OutputLogPath}");
            if (_tryRunElevated(arguments, Timeout.InfiniteTimeSpan))
            {
                return 0;
            }
            PrintElevatedRunIncomplete();
            return 1;
        }

        PrintElevationFailure(arguments);
        return 1;
    }

    void PrintElevatedRunIncomplete()
    {
        _output.WriteLine("------------------------------------------------------------------");
        _output.WriteLine("THE ELEVATED RUN DID NOT COMPLETE SUCCESSFULLY.");
        _output.WriteLine($"If the elevated run started, its output is in {OutputLogPath}");
        _output.WriteLine("------------------------------------------------------------------");
    }
}
#endif
