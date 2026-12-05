using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     A start failure that is not a process failure is a programming error: it propagates from both callers of the
///     shared runner instead of reading as a declined launch. No real process or UAC prompt is involved.
/// </summary>
[TestClass]
public class ElevatedProcessRunnerTests
{
    [TestMethod]
    public void TryRunElevated_NonProcessExceptionFromStart_Propagates()
    {
        var provider = new DefaultElevationProvider(new ElevationSeams
        {
            IsWindows = () => true,
            GetProcessPath = () => @"C:\app\MyApp.exe",
            IsUserInteractive = () => true,
            StartProcess = _ => throw new ArgumentException("programming error")
        });

        Assert.ThrowsExactly<ArgumentException>(() => provider.TryRunElevated(["--test"], TimeSpan.FromSeconds(60)));
    }

    [TestMethod]
    public void RunPowerShell_NonProcessExceptionFromStart_Propagates()
    {
        var sequence = new DefenderExclusionSequence(new ElevationSeams
        {
            StartProcess = _ => throw new ArgumentException("programming error")
        });

        Assert.ThrowsExactly<ArgumentException>(() => sequence.RunPowerShell("exit 0", elevated: false));
    }
}
