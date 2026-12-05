using System.Diagnostics;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A process-start delegate for the elevation seams that records the <see cref="ProcessStartInfo" /> it was
///     given and returns an unstarted <see cref="Process" />.
/// </summary>
sealed class ProcessStartCapture
{
    public ProcessStartInfo? StartInfo { get; private set; }

    public Process Start(ProcessStartInfo startInfo)
    {
        StartInfo = startInfo;
        return new Process();
    }
}
