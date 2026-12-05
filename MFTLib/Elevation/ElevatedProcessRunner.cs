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
        _waitForExit = seams.WaitForExit ?? DefenderExclusionSequence.WaitForExit;
        _killProcess = seams.KillProcess ?? DefenderExclusionSequence.Kill;
        _getExitCode = seams.GetExitCode ?? DefenderExclusionSequence.ExitCode;
    }

    /// <summary>
    ///     True only when the process starts, exits within <paramref name="timeout" /> and returns exit code zero; a process
    ///     still running at the timeout is killed. A declined UAC prompt (<see cref="Win32Exception" />) and a process that
    ///     vanished or never started (<see cref="InvalidOperationException" />) are failed runs. Any other exception is a
    ///     programming error and propagates.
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
