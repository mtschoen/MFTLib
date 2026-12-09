using System.ComponentModel;
using System.Diagnostics;

namespace MFTLib;

/// <summary>
///     The one start, wait, kill-on-timeout and exit-code sequence behind <see cref="DefaultElevationProvider" /> and
///     <see cref="DefenderExclusionSequence" />. Callers build the <see cref="ProcessStartInfo" /> and validate the timeout.
/// </summary>
sealed class ElevatedProcessRunner
{
    readonly Func<ProcessStartInfo, Process?> _startProcess;
    readonly Func<Process, TimeSpan, bool> _waitForExit;
    readonly Action<Process> _killProcess;
    readonly Func<Process, int> _getExitCode;

    internal ElevatedProcessRunner(ElevationSeams seams)
    {
        _startProcess = seams.StartProcess ?? Process.Start;
        _waitForExit = seams.WaitForExit ?? WaitForExit;
        _killProcess = seams.KillProcess ?? Kill;
        _getExitCode = seams.GetExitCode ?? ExitCode;
    }

    internal static bool WaitForExit(Process process, TimeSpan timeout) => process.WaitForExit(timeout);

    internal static void Kill(Process process) => process.Kill();

    internal static int ExitCode(Process process) => process.ExitCode;

    /// <summary>
    ///     Returns true only when the process starts, exits within <paramref name="timeout" /> and returns exit code zero.
    ///     On timeout, the runner attempts to kill the process. It returns false for <see cref="Win32Exception" />,
    ///     <see cref="InvalidOperationException" /> and their subclasses. Other exceptions propagate.
    /// </summary>
    internal bool Run(ProcessStartInfo startInfo, TimeSpan timeout)
    {
        try
        {
            using var process = _startProcess(startInfo);
            if (process is null)
            {
                return false;
            }

            if (!_waitForExit(process, timeout))
            {
                _killProcess(process);
                return false;
            }

            return _getExitCode(process) == 0;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
