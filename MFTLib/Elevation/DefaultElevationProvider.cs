using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace MFTLib;

sealed class DefaultElevationProvider : IElevationProvider
{
    // Swappable dependencies for testability - tests build a provider with fakes to exercise
    // defensive branches (non-Windows, null process path, process start failures)
    // that cannot be triggered in a normal Windows test environment.
    readonly Func<bool> _isWindows;
    readonly Func<string?> _getProcessPath;
    readonly ElevatedProcessRunner _runner;
    readonly Func<bool> _isUserInteractive;

    internal DefaultElevationProvider(ElevationSeams? seams = null)
    {
        seams ??= new ElevationSeams();
        _isWindows = seams.IsWindows ?? (() => RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
        _getProcessPath = seams.GetProcessPath ?? (() => Environment.ProcessPath);
        _runner = new ElevatedProcessRunner(seams);
        _isUserInteractive = seams.IsUserInteractive ?? (() => Environment.UserInteractive);
    }

    [SuppressMessage("Interoperability", "CA1416", Justification = "Guarded by the _isWindows runtime check")]
    public bool IsElevated()
    {
        if (!_isWindows())
        {
            return false;
        }

        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public bool CanSelfElevate()
    {
        if (!_isWindows())
        {
            return false;
        }

        var processPath = _getProcessPath();
        if (string.IsNullOrEmpty(processPath))
        {
            return false;
        }

        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // ShellExecuteEx with the "runas" verb needs an interactive desktop to show
        // the UAC consent dialog. Without one (Session 0 services, CI runners) it
        // cannot self-elevate.
        if (!_isUserInteractive())
        {
            return false;
        }

        return true;
    }

    public bool TryRunElevated(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        if (!CanSelfElevate())
        {
            return false;
        }

        var totalMilliseconds = (long)timeout.TotalMilliseconds;
        if (totalMilliseconds < -1 || totalMilliseconds > int.MaxValue || (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan))
        {
            return false;
        }

        var exePath = _getProcessPath();

        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            Verb = "runas",
            UseShellExecute = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return _runner.Run(startInfo, timeout);
    }
}

/// <summary>Replacements for the provider's platform and process dependencies; a null member keeps the production behavior.</summary>
sealed record ElevationSeams
{
    internal Func<bool>? IsWindows { get; init; }
    internal Func<string?>? GetProcessPath { get; init; }
    internal Func<ProcessStartInfo, Process?>? StartProcess { get; init; }
    internal Func<bool>? IsUserInteractive { get; init; }
    internal Func<Process, TimeSpan, bool>? WaitForExit { get; init; }
    internal Action<Process>? KillProcess { get; init; }
    internal Func<Process, int>? GetExitCode { get; init; }
}
