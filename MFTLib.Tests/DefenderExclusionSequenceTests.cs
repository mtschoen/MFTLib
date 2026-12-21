using System.Text.RegularExpressions;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The Windows Defender exclusion sequence: the three-branch dispatch, the timeout rule, the script, the
///     input validation and the one PowerShell runner. Every launch is scripted, so no test raises a UAC prompt,
///     starts a real PowerShell or touches real Defender settings.
/// </summary>
[TestClass]
[DoNotParallelize]
public partial class DefenderExclusionSequenceTests
{
    static readonly string[] OneName = ["app.exe"];

    const string ImportPrefix =
        @"Import-Module -Name (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\Modules\Defender\Defender.psd1') -ErrorAction Stop; ";
    static readonly string[] Relaunch = ["--elevated-defender"];

    sealed class FakeElevation(bool elevated, bool canSelfElevate, bool relaunchResult = true) : IElevationProvider
    {
        public List<(IReadOnlyList<string> Arguments, TimeSpan Timeout)> Relaunches { get; } = [];

        public bool IsElevated() => elevated;

        public bool CanSelfElevate() => canSelfElevate;

        public bool TryRunElevated(IReadOnlyList<string> arguments, TimeSpan timeout)
        {
            Relaunches.Add((arguments, timeout));
            return relaunchResult;
        }
    }

    sealed class RecordingRunner(bool result = true)
    {
        public List<(string Script, bool Elevated)> Launches { get; } = [];

        public bool Run(string script, bool elevated)
        {
            Launches.Add((script, elevated));
            return result;
        }
    }

    // --- dispatch ---

    [TestMethod]
    public void Run_AlreadyElevated_RunsThePowerShellDirectlyWithoutTheElevationVerb()
    {
        var elevation = new FakeElevation(elevated: true, canSelfElevate: true);
        var runner = new RecordingRunner();

        var result = DefenderExclusionSequence.Run(OneName, Relaunch, elevation, true, runner.Run);

        Assert.IsTrue(result);
        Assert.IsEmpty(elevation.Relaunches);
        Assert.AreEqual((ImportPrefix + "Defender\\Add-MpPreference -ExclusionProcess 'app.exe' -ErrorAction Stop", false), runner.Launches.Single());
    }

    [TestMethod]
    public void Run_AlreadyElevatedAndThePowerShellFails_ReturnsFalse()
    {
        var runner = new RecordingRunner(result: false);

        Assert.IsFalse(DefenderExclusionSequence.Run(OneName, Relaunch, new FakeElevation(true, false), true, runner.Run));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Run_CanSelfElevate_RelaunchesWithTheArgumentsAndReturnsItsResultWithoutPowerShell(bool relaunchResult)
    {
        var elevation = new FakeElevation(elevated: false, canSelfElevate: true, relaunchResult);
        var runner = new RecordingRunner();

        var result = DefenderExclusionSequence.Run(OneName, Relaunch, elevation, true, runner.Run);

        Assert.AreEqual(relaunchResult, result);
        Assert.IsEmpty(runner.Launches);
        var (arguments, timeout) = elevation.Relaunches.Single();
        Assert.AreSequenceEqual(Relaunch, [.. arguments]);
        Assert.AreEqual(DefenderExclusionSequence.ElevatedTimeout, timeout);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Run_CannotSelfElevate_UsesTheElevatedPowerShellAndReturnsItsResult(bool powerShellResult)
    {
        var elevation = new FakeElevation(elevated: false, canSelfElevate: false);
        var runner = new RecordingRunner(powerShellResult);

        var result = DefenderExclusionSequence.Run(OneName, Relaunch, elevation, true, runner.Run);

        Assert.AreEqual(powerShellResult, result);
        Assert.IsEmpty(elevation.Relaunches);
        Assert.IsTrue(runner.Launches.Single().Elevated);
    }

    [TestMethod]
    public void Run_NotWindows_ReturnsFalseWithoutAskingElevationOrLaunchingAnything()
    {
        var elevation = new FakeElevation(true, true);
        var runner = new RecordingRunner();

        Assert.IsFalse(DefenderExclusionSequence.Run(OneName, Relaunch, elevation, false, runner.Run));
        Assert.IsEmpty(elevation.Relaunches);
        Assert.IsEmpty(runner.Launches);
    }

    [TestMethod]
    public void ElevatedTimeout_ExceedsThePowerShellTimeoutWithSlackToStartAndExit()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(30), DefenderExclusionSequence.PowerShellTimeout);
        Assert.IsGreaterThan(DefenderExclusionSequence.PowerShellTimeout, DefenderExclusionSequence.ElevatedTimeout);
        Assert.AreEqual(
            DefenderExclusionSequence.PowerShellTimeout + DefenderExclusionSequence.ElevatedChildSlack,
            DefenderExclusionSequence.ElevatedTimeout);
    }

    // --- script text ---

    [TestMethod]
    public void BuildScript_OneName_IsOneAddMpPreferenceCommand()
    {
        Assert.AreEqual(
            ImportPrefix + "Defender\\Add-MpPreference -ExclusionProcess 'git.exe' -ErrorAction Stop",
            DefenderExclusionSequence.BuildScript(["git.exe"]));
    }

    [TestMethod]
    public void BuildScript_ImportsTheSystemModuleByAbsolutePathAndNeverCallsABareMpCmdlet()
    {
        var script = DefenderExclusionSequence.BuildScript(["git.exe", "app.exe"]);

        Assert.StartsWith("Import-Module -Name (Join-Path $env:SystemRoot ", script);
        Assert.Contains(@"System32\WindowsPowerShell\v1.0\Modules\Defender\Defender.psd1", script);
        Assert.Contains("-ErrorAction Stop", script);
        Assert.AreEqual(2, QualifiedDefenderCommandRegex().Count(script));
        Assert.IsEmpty(UnqualifiedDefenderCommandRegex().Matches(script));
    }

    [TestMethod]
    public void BuildScript_SeveralNames_JoinsOneCommandPerNameInOrder()
    {
        Assert.AreEqual(
            ImportPrefix + "Defender\\Add-MpPreference -ExclusionProcess 'git.exe' -ErrorAction Stop; "
            + "Defender\\Add-MpPreference -ExclusionProcess 'My App-1_2+x.exe' -ErrorAction Stop",
            DefenderExclusionSequence.BuildScript(["git.exe", "My App-1_2+x.exe"]));
    }

    // --- input safety ---

    [TestMethod]
    [DataRow("", DisplayName = "empty")]
    [DataRow("   ", DisplayName = "whitespace-only")]
    [DataRow(" app.exe", DisplayName = "leading-space")]
    [DataRow("app.exe ", DisplayName = "trailing-space")]
    [DataRow("..", DisplayName = "dots-only")]
    [DataRow("a'b.exe", DisplayName = "single-quote")]
    [DataRow("a\"b.exe", DisplayName = "double-quote")]
    [DataRow("a;b.exe", DisplayName = "semicolon")]
    [DataRow("a`b.exe", DisplayName = "backtick")]
    [DataRow("a$b.exe", DisplayName = "dollar")]
    [DataRow("a|b.exe", DisplayName = "pipe")]
    [DataRow("a&b.exe", DisplayName = "ampersand")]
    [DataRow("a(b).exe", DisplayName = "parentheses")]
    [DataRow("a\\b.exe", DisplayName = "backslash")]
    [DataRow("C:\\a.exe", DisplayName = "drive-path")]
    [DataRow("a/b.exe", DisplayName = "slash")]
    [DataRow("a\nb.exe", DisplayName = "newline")]
    [DataRow("a\tb.exe", DisplayName = "tab")]
    public void BuildScript_NameThatIsNotAPlainFileName_IsRefused(string name)
    {
        Assert.ThrowsExactly<ArgumentException>(() => DefenderExclusionSequence.BuildScript(["ok.exe", name]));
    }

    [TestMethod]
    public void BuildScript_NullName_IsRefused()
    {
        Assert.ThrowsExactly<ArgumentException>(() => DefenderExclusionSequence.BuildScript([null!]));
    }

    [TestMethod]
    public void BuildScript_InvalidName_ReportsThePublicParameterName()
    {
        var exception = Assert.ThrowsExactly<ArgumentException>(() => DefenderExclusionSequence.BuildScript(["a;b.exe"]));

        Assert.AreEqual("processNames", exception.ParamName);
    }

    [TestMethod]
    public void BuildScript_EmptyList_IsRefused()
    {
        Assert.ThrowsExactly<ArgumentException>(() => DefenderExclusionSequence.BuildScript([]));
    }

    [TestMethod]
    public void BuildScript_NullList_IsRefused()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => DefenderExclusionSequence.BuildScript(null!));
    }

    [TestMethod]
    public void Run_NullRelaunchArguments_IsRefused()
    {
        Assert.ThrowsExactly<ArgumentNullException>(
            () => DefenderExclusionSequence.Run(OneName, null!, new FakeElevation(true, true), true, new RecordingRunner().Run));
    }

    [TestMethod]
    public void Run_InvalidNameOnANonWindowsPlatform_StillThrowsBeforeAnythingElse()
    {
        var elevation = new FakeElevation(true, true);
        var runner = new RecordingRunner();

        Assert.ThrowsExactly<ArgumentException>(
            () => DefenderExclusionSequence.Run(["a;b.exe"], Relaunch, elevation, false, runner.Run));
        Assert.IsEmpty(runner.Launches);
    }

    // --- the public member and the test-extension scope ---

    [TestMethod]
    public void TryAddDefenderProcessExclusions_NullElevation_UsesTheDefaultProviderOnlyAfterValidation()
    {
        Assert.ThrowsExactly<ArgumentException>(
            () => ElevationUtilities.TryAddDefenderProcessExclusions(["a;b.exe"], Relaunch));
    }

    [TestMethod]
    public void TryAddDefenderProcessExclusions_WithoutAScope_RefusesAnInvalidNameBeforeAnyLaunch()
    {
        Assert.ThrowsExactly<ArgumentException>(
            () => ElevationUtilities.TryAddDefenderProcessExclusions([""], Relaunch, new FakeElevation(true, true)));
    }

    [TestMethod]
    public void TryAddDefenderProcessExclusions_UnderAScope_RecordsTheLaunchOnWindowsAndReportsNotAppliedElsewhere()
    {
        using var scripted = DefenderExclusionIsolation.ScriptPowerShell();

        var applied = ElevationUtilities.TryAddDefenderProcessExclusions(
            OneName, Relaunch, new FakeElevation(elevated: true, canSelfElevate: false));

        Assert.AreEqual(OperatingSystem.IsWindows(), applied);
        Assert.HasCount(OperatingSystem.IsWindows() ? 1 : 0, scripted.Launches);
    }

    [TestMethod]
    public void ScriptPowerShell_RecordsEachLaunchAndReportsTheScriptedOutcome()
    {
        var runner = DefenderExclusionSequence.RunnerOverride;
        Assert.IsNull(runner);

        using (var failing = DefenderExclusionIsolation.ScriptPowerShell(succeeds: false))
        {
            var result = DefenderExclusionSequence.Run(
                OneName, Relaunch, new FakeElevation(false, false), true, DefenderExclusionSequence.RunnerOverride!);

            Assert.IsFalse(result);
            var launch = failing.Launches.Single();
            Assert.AreEqual(ImportPrefix + "Defender\\Add-MpPreference -ExclusionProcess 'app.exe' -ErrorAction Stop", launch.Script);
            Assert.IsTrue(launch.IsElevated);
        }

        using var succeeding = DefenderExclusionIsolation.ScriptPowerShell();
        Assert.IsTrue(DefenderExclusionSequence.RunnerOverride!("script", false));
        Assert.AreEqual("script", succeeding.Launches.Single().Script);
        Assert.IsFalse(succeeding.Launches.Single().IsElevated);
    }

    [TestMethod]
    public void ScriptPowerShell_NestedScope_IsRefusedUntilTheFirstIsDisposed()
    {
        var first = DefenderExclusionIsolation.ScriptPowerShell();
        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => DefenderExclusionIsolation.ScriptPowerShell());
        }
        finally
        {
            first.Dispose();
        }

        first.Dispose();
        Assert.IsNull(DefenderExclusionSequence.RunnerOverride);
        DefenderExclusionIsolation.ScriptPowerShell().Dispose();
    }

    [GeneratedRegex(@"Defender\\Add-MpPreference")]
    private static partial Regex QualifiedDefenderCommandRegex();

    [GeneratedRegex(@"(?<!Defender\\)Add-MpPreference")]
    private static partial Regex UnqualifiedDefenderCommandRegex();
}
