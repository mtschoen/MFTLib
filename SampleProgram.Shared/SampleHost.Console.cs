using System.Runtime.InteropServices;

#if SAMPLE_WATCH
namespace SampleProgram.Watch;
#elif VOLUME_ACCURACY
namespace VolumeAccuracy;
#else
namespace SampleProgram.Direct;
#endif

// Console primitives and failure reporting: a key press before the window closes, asked
// only when this process owns the console window and somebody is attending. The entry point probes the window and
// passes the answer in, so every decision below runs in tests.
partial class SampleHost
{
    internal const string PausePrompt = "Press any key to close this window.";

    readonly TextReader _input;

    // Only the Direct output-log relaunch sets this: an elevated relaunch writes to output.log and its window closes at
    // once, so the unelevated parent holds the window. Watch never sets it and always pauses when attended.
    bool _outputRedirectedToFile;

    /// <summary>
    ///     Runs the command line, reports an escaping failure as one readable line, then holds an attended console window
    ///     open until a key press when <paramref name="ownsWindow" /> says this process alone owns it.
    /// </summary>
    internal int RunAndPause(string[] arguments, bool ownsWindow)
    {
        _outputRedirectedToFile = false;
        int exitCode;
        try
        {
            exitCode = Run(arguments);
        }
        catch (Exception exception)
        {
            WriteFailure("Error: ", exception);
            exitCode = 1;
        }

        if (!_outputRedirectedToFile)
        {
            PauseBeforeExit(ownsWindow);
        }

        return exitCode;
    }

    internal void PauseBeforeExit(bool ownsWindow)
    {
        if (IsUnattended() || !ownsWindow)
        {
            return;
        }
        _output.WriteLine(PausePrompt);
        _input.Read();
    }

    // The type and message of the failure and of everything it wraps, one line each; no stack trace.
    void WriteFailure(string prefix, Exception exception)
    {
        _output.WriteLine($"{prefix}{exception.GetType().Name}: {exception.Message}");
        IEnumerable<Exception> inner = exception is AggregateException aggregate ? aggregate.InnerExceptions : exception.InnerException is { } single ? [single] : [];
        foreach (var cause in inner)
        {
            WriteFailure("  caused by ", cause);
        }
    }

    // A console window launched from Explorer has this process alone attached; a shell run has the shell attached too.
    internal static bool OwnsConsoleWindowNative()
    {
        if (!OperatingSystem.IsWindows() || Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            return false;
        }

        var attached = new uint[2];
        return GetConsoleProcessList(attached, (uint)attached.Length) == 1;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetConsoleProcessList([Out] uint[] processList, uint processCount);
}
