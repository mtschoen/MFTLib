using System.ComponentModel;
using System.Diagnostics;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The one PowerShell runner: the launch shape, quoting, exit codes, timeouts and start failures.
public partial class DefenderExclusionSequenceTests
{
    // --- the one PowerShell runner ---

    static readonly string TrustedPowerShellPath =
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    [TestMethod]
    public void PowerShellPath_IsTheSystemDirectoryCopyNotASearchedName()
    {
        Assert.AreEqual(TrustedPowerShellPath, DefenderExclusionSequence.PowerShellPath);
        Assert.AreNotEqual("powershell.exe", DefenderExclusionSequence.PowerShellPath);
        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(Path.IsPathFullyQualified(DefenderExclusionSequence.PowerShellPath), DefenderExclusionSequence.PowerShellPath);
        }
    }

    static DefenderExclusionSequence SequenceOver(
        Func<ProcessStartInfo, Process?>? startProcess = null,
        Func<Process, TimeSpan, bool>? waitForExit = null,
        Action<Process>? killProcess = null,
        int exitCode = 0)
    {
        return new DefenderExclusionSequence(new ElevationSeams
        {
            StartProcess = startProcess ?? (_ => new Process()),
            WaitForExit = waitForExit ?? ((_, _) => true),
            KillProcess = killProcess ?? (_ => { }),
            GetExitCode = _ => exitCode
        });
    }

    const string SampleScript = "Add-MpPreference -ExclusionProcess 'app.exe' -ErrorAction Stop";

    [TestMethod]
    public void RunPowerShell_Elevated_UsesTheRunAsVerbAndPassesTheScriptAsOneQuotedCommand()
    {
        var capture = new ProcessStartCapture();
        var sequence = SequenceOver(capture.Start);

        Assert.IsTrue(sequence.RunPowerShell(SampleScript, elevated: true));

        var started = capture.StartInfo;
        Assert.IsNotNull(started);
        Assert.AreEqual(TrustedPowerShellPath, started.FileName);
        Assert.AreEqual("runas", started.Verb);
        Assert.IsTrue(started.UseShellExecute);
        Assert.IsEmpty(started.ArgumentList);
        Assert.AreEqual($"-NoProfile -NonInteractive -Command \"{SampleScript}\"", started.Arguments);
        AssertNoScriptFile(started.Arguments);
    }

    [TestMethod]
    public void RunPowerShell_NotElevated_PassesTheScriptAsTheCommandArgument()
    {
        var capture = new ProcessStartCapture();
        var sequence = SequenceOver(capture.Start);

        Assert.IsTrue(sequence.RunPowerShell(SampleScript, elevated: false));

        var started = capture.StartInfo;
        Assert.IsNotNull(started);
        Assert.AreSequenceEqual(["-NoProfile", "-NonInteractive", "-Command", SampleScript], [.. started.ArgumentList]);
        Assert.AreEqual(string.Empty, started.Arguments);
        AssertNoScriptFile(string.Join(' ', started.ArgumentList));
    }

    [TestMethod]
    public void RunPowerShell_ProductionScript_SurvivesTheElevatedQuotingAsOneArgument()
    {
        var script = DefenderExclusionSequence.BuildScript(["app.exe", "my app.exe"]);
        var capture = new ProcessStartCapture();
        var sequence = SequenceOver(capture.Start);

        Assert.IsTrue(sequence.RunPowerShell(script, elevated: true));

        var started = capture.StartInfo;
        Assert.IsNotNull(started);
        Assert.AreEqual($"-NoProfile -NonInteractive -Command \"{script}\"", started.Arguments);
        Assert.DoesNotContain("\"", script);
    }

    [TestMethod]
    [DataRow("plain", "\"plain\"")]
    [DataRow("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [DataRow("ends with slash\\", "\"ends with slash\\\\\"")]
    [DataRow("slash \\\" quote", "\"slash \\\\\\\" quote\"")]
    [DataRow("C:\\dir\\file", "\"C:\\dir\\file\"")]
    public void QuoteArgument_FollowsTheWindowsCommandLineRules(string argument, string expected)
    {
        Assert.AreEqual(expected, DefenderExclusionSequence.QuoteArgument(argument));
    }

    static void AssertNoScriptFile(string arguments)
    {
        Assert.DoesNotContain("-File", arguments);
        Assert.DoesNotContain("-EncodedCommand", arguments);
        Assert.DoesNotContain(".ps1", arguments);
        Assert.DoesNotContain(Path.GetTempPath(), arguments);
    }

    [TestMethod]
    public void RunPowerShell_NotElevated_StartsWithoutShellExecuteOrVerb()
    {
        var capture = new ProcessStartCapture();
        var sequence = SequenceOver(capture.Start);

        Assert.IsTrue(sequence.RunPowerShell("script", elevated: false));

        var started = capture.StartInfo;
        Assert.IsNotNull(started);
        Assert.AreEqual(string.Empty, started.Verb);
        Assert.IsFalse(started.UseShellExecute);
        Assert.AreEqual(TrustedPowerShellPath, started.FileName, "The direct, already elevated branch must not search PATH either.");
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, false)]
    public void RunPowerShell_Exit_IsAppliedOnlyForZeroAndNeverKills(int exitCode, bool expected)
    {
        var killed = new List<Process>();
        var sequence = SequenceOver(killProcess: killed.Add, exitCode: exitCode);

        Assert.AreEqual(expected, sequence.RunPowerShell("script", false));
        Assert.IsEmpty(killed);
    }

    [TestMethod]
    public void DefaultProcessOperations_OnAProcessThatNeverStarted_ThrowInvalidOperation()
    {
        ThrowsInvalidOperation(process => ElevatedProcessRunner.WaitForExit(process, TimeSpan.Zero));
        ThrowsInvalidOperation(ElevatedProcessRunner.Kill);
        ThrowsInvalidOperation(process => ElevatedProcessRunner.ExitCode(process));
    }

    static void ThrowsInvalidOperation(Action<Process> operation)
    {
        using var neverStarted = new Process();
        try
        {
            operation(neverStarted);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        Assert.Fail("A process that never started has nothing to wait for, kill or read an exit code from.");
    }

    [TestMethod]
    public void RunPowerShell_ProcessDoesNotStart_ReturnsFalse()
    {
        Assert.IsFalse(SequenceOver(startProcess: _ => null).RunPowerShell("script", true));
    }

    [TestMethod]
    public void RunPowerShell_WaitTimesOut_WaitsThePowerShellTimeoutKillsAndReturnsFalse()
    {
        var waited = new List<TimeSpan>();
        var killed = new List<Process>();
        var sequence = SequenceOver(
            waitForExit: (_, timeout) =>
            {
                waited.Add(timeout);
                return false;
            },
            killProcess: killed.Add);

        Assert.IsFalse(sequence.RunPowerShell("script", true));
        Assert.AreSequenceEqual([DefenderExclusionSequence.PowerShellTimeout], waited);
        Assert.HasCount(1, killed);
    }

    [TestMethod]
    public void RunPowerShell_KillFails_ReturnsFalse()
    {
        var sequence = SequenceOver(
            waitForExit: (_, _) => false,
            killProcess: _ => throw new InvalidOperationException("already exited"));

        Assert.IsFalse(sequence.RunPowerShell("script", true));
    }

    [TestMethod]
    public void RunPowerShell_UacDeclined_ReturnsFalse()
    {
        var sequence = SequenceOver(startProcess: _ => throw new Win32Exception(1223));

        Assert.IsFalse(sequence.RunPowerShell("script", true));
    }

    [TestMethod]
    public void RunPowerShell_ExceptionThatIsNotAStartFailure_Propagates()
    {
        var sequence = SequenceOver(startProcess: _ => throw new NotSupportedException("unexpected"));

        Assert.ThrowsExactly<NotSupportedException>(() => sequence.RunPowerShell("script", true));
    }
}
