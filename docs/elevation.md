# Elevation: attended and unattended runs

Reading a volume's MFT needs administrator rights, so a Direct sample scan of a live volume relaunches itself elevated, a Watch sample verb launches
the elevated broker, and Windows shows a UAC consent prompt. There are exactly two ways to work, and you pick by whether the owner is at
the desktop.

Self-elevation requires Windows, a known executable other than the `dotnet` host, and an interactive desktop.
`CanSelfElevate` returns false otherwise, and both self-relaunch and broker launch decline before starting a process.

The unelevated client creates the broker's pipes with a DACL that grants only the current user's SID, and the elevated broker connects as the client end. The broker does not use `PipeOptions.CurrentUserOnly`: .NET compares the pipe owner with the token's owner SID, and an elevated token's owner is Administrators while its user SID is the same as the unelevated user's, so the option would refuse the connection. The broker instead checks the connected pipe's DACL names only its own user SID and offers only `TokenImpersonationLevel.Identification`. A broker that finds no control pipe within 30 seconds exits with code 1. [Broker lifetime](broker-lifetime.md) has the contract.

Once an elevated broker is running, it serves whole-volume metadata (the full MFT and live USN journal of any NTFS volume) to any same-user process able to reach the client; Windows UAC does not treat the boundary between an unelevated process and an elevated process under the same user account as a security boundary. Validating that channel pipe names match `mft-` plus 8 ASCII Base64Url characters and that scan section names match `mftlib-block-<volume>-` plus 32 ASCII hex digits for the channel's volume constrains which kernel objects the broker will open or map, without providing authentication or an ownership guarantee over those names. `UsnJournalSettings.QueryMaximumRecommendedSize` exposes the volume's maximum recommended journal size (5% of the volume's total size read at request time, rounded down to a multiple of 1 MiB) before elevation, and `GrowUsnJournal` treats that recommended cap as a soft safety rail: without an explicit override it clamps requests above the cap and reports `UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended`, with `allowAboveMaximumRecommendedSize: true` it applies the requested size in full (the size asked of Windows is always rounded up to a multiple of 1 MiB) and reports `UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride`. All three rest on the post-call read-back: if the read-back maximum does not exceed the pre-call maximum it reports `UsnJournalGrowthOutcome.Unchanged`, and if it grew but stayed below the size asked of Windows it reports `UsnJournalGrowthOutcome.GrewLessThanRequested`.

A full `dotnet test` run raises no prompt in either mode. Every test that reaches a program's entry point
passes a command line the parser refuses, so it prints usage and returns before any elevation; every other test of the relaunch stubs the
dialog, `_canSelfElevate` and `_tryRunElevated`. Tests that need an elevated process skip themselves when the
process is not elevated.

## Attended: the owner is at the keyboard

Run a sample normally. This is allowed and expected, including from a lane running a smoke test.

```powershell
.\SampleProgram.Direct\bin\x64\Release\net10.0\SampleProgram.Direct.exe search C --name notes
```

Before the UAC prompt, a system-modal heads-up dialog (with a beep) names SampleProgram, says a UAC prompt will
follow and why, and lists the executable and the exact arguments. Press OK to continue or Cancel to stop and get
the manual-elevation instructions. A dismissal within 0.75 seconds is treated as an accidental key press and the
dialog is shown again. A dialog nobody answers for five minutes counts as Cancel, so a run left unattended does not
hang: no UAC prompt, the manual-elevation fallback, exit code 1.

A Watch verb that opens an index (`scan`, `watch`, `rescan`, `journal`) stays unelevated and the broker it
launches asks for elevation, so an attended, unelevated run shows the same heads-up dialog before the broker launch;
Cancel or the five-minute timeout skips the launch with the same fallback text and exit code 1. `cache` and
`elevation-status` touch no volume and show no dialog, and neither does Direct with `--source dump`. A Watch index verb
run with `--producer walk` reads no MFT and launches no broker, so it shows no dialog either; `journal` with
`--maximum-size` is the exception, because journal growth goes through the broker whichever producer opened the root.

The heads-up gate precedes creation of the scan's `BrokerSession`. One session serves the
whole run and launches its broker only when a volume needs a scan; offline volumes do not
launch it. A session-construction failure is printed as `Error creating broker session: ...`.
A lazy launch failure is reported as `Error on root X: ...` for the root that settles failed, or `Error opening the index: ...` when the open itself throws.
Watch waits the default 30 seconds for the elevated broker to connect unless `--connect-timeout N` names another wait in seconds.

## Coverage and release scripts

`scripts/coverage-child.ps1` is the one place the repository scripts elevate (the `runas` verb in `Start-CoverageChild`).
`run-coverage.ps1`, `native-coverage-elevated.ps1` and `release.ps1` (through `run-coverage.ps1`) reach it, so each attended elevation is preceded by the same heads-up
as the samples: a system-modal `WScript.Shell.Popup` (flags 4096 + 64 + 1, so it takes the foreground and plays the information sound) naming the script, saying a UAC
prompt follows and why (elevated admin tests and coverage), and listing the elevated command. OK continues; Cancel stops with a clear message and a nonzero exit.
A dismissal within 0.75 seconds is shown again, and five minutes unanswered (Popup returns -1) counts as Cancel with no UAC prompt.
`MFTLIB_SAMPLE_UNATTENDED=1` skips elevation with a message and the same nonzero exit, never showing the dialog; `run-coverage.ps1 -NonInteractive` and `native-coverage-elevated.ps1 -NoElevation` never elevate.
The dialog is the replaceable function `Invoke-ElevationPopup`, which `test-native-coverage-elevated.ps1` stubs to cover OK, Cancel, quick dismissal and timeout. The same suite exercises both coverage callers through the shared `Start-CoverageChild` seam and verifies one process start per child without raising UAC.

## Double-click and bare launches

A sample started from Explorer owns its console window, which closes when the process ends. Each sample therefore
prints `Press any key to close this window.` and waits for a key press before exit when this process is the only one
attached to its console, neither input nor output is redirected, and `MFTLIB_SAMPLE_UNATTENDED` is not `1`. A run from an
existing shell never waits. The success, the usage after a parse error (exit 2) and an elevation that was declined
(exit 1) are all left on screen this way.

Direct local scans relaunch themselves elevated, waiting indefinitely for the elevated child process to finish; the
elevated run writes to `output.log` beside the executable, the unelevated console prints that path before it starts
the elevated run, and the elevated window closes without waiting.

Watch with no arguments is `watch` over every ready local NTFS volume: it prints which volumes it chose, scans each with a
running row count (a line each 250000 rows within a scan phase), then prints changes while accepting `add-root <path>`.
Enter or end of input stops. `--seconds N` replaces the command loop with a fixed length, and an unattended run that is elevated, and any run whose input is redirected,
watches for ten seconds. An unattended run that is not elevated exits 1 without watching, as the Unattended section
below describes, unless it runs with `--producer walk`, which needs no elevation. `scan` makes one pass per listed root and returns. Any root that failed makes the exit code 1.

## Windows Defender process exclusions

`ElevationUtilities.TryAddDefenderProcessExclusions(processNames, relaunchArguments, elevation = null)` adds Windows Defender
process exclusions so scanning is not slowed. It is the one sequence both consumers use:

- not Windows: returns false and launches nothing;
- elevated: runs Windows PowerShell directly (no `runas`);
- able to self-elevate: `IElevationProvider.TryRunElevated(relaunchArguments, 60 seconds)`, whose elevated child calls
  the same member with the same names and, being elevated, runs the exclusions itself;
- otherwise: an elevated Windows PowerShell through the `runas` verb (the case of `dotnet run`).

The result is true only when the run exits with code zero. A declined UAC prompt, a process that does not start, a
non-zero exit and a timeout are all false. One PowerShell runner serves both PowerShell branches, starts the Windows PowerShell under the system directory
(`WindowsPowerShell\v1.0\powershell.exe`, by absolute path, never a name found through PATH or the current directory), and waits 30 seconds
before it kills the process; the self-elevated child gets 60 seconds, so the outer wait always outlasts the inner one.

Each name must be a plain file name: letters, digits, `.`, `-`, `_`, `+` and inner spaces, with at least one letter or
digit. Anything else (empty, whitespace-only, quotes, semicolons, backticks, dollar signs, pipes, path separators)
throws `ArgumentException` before anything runs, even off Windows. The script first imports the system
Defender module by absolute path (`Import-Module` of `$env:SystemRoot\System32\WindowsPowerShell\v1.0\Modules\Defender\Defender.psd1`,
`-ErrorAction Stop`), so a module planted in a per-user `PSModulePath` directory is never autoloaded into the
elevated session, then runs one single-quoted module-qualified `Defender\Add-MpPreference -ExclusionProcess`
literal per name, so a name cannot inject a command. PowerShell receives the script as
`-NoProfile -NonInteractive -Command <script>`: no temporary file is written and no encoded command is used. The direct
launch (by an already elevated process) passes the script as a separate `ArgumentList` entry; for the `runas` branch,
this runner chooses to set one `Arguments` string with the script quoted as one argument.

Tests use `MFTLibTestExtensions.DefenderExclusionIsolation.ScriptPowerShell`, a process-global scope (use a nonparallel
fixture) that returns a `ScriptedPowerShell`, which records each PowerShell launch in `Launches` and reports a chosen outcome. A fake `IElevationProvider` decides the
branch, so no test raises a UAC prompt, starts a real PowerShell or changes real Defender settings.

`SampleProgram.Direct exclude-defender` calls it for its own executable. The verb takes no root and runs only when named.
An elevated run (the relaunched child) writes to `output.log` and never waits for a key. An attended, unelevated run shows
the heads-up dialog once, before the library call and so before either UAC route; Cancel or the five-minute timeout means
no library call, a printed line and exit 1. Under `MFTLIB_SAMPLE_UNATTENDED=1` an unelevated run prints that elevation was
skipped, launches nothing and exits 1.

## Unattended: the owner said to proceed autonomously, or nobody is at the desktop

Set the environment variable once for the whole session; every lane and child process inherits it.

```powershell
$env:MFTLIB_SAMPLE_UNATTENDED = '1'      # PowerShell
```

```bash
export MFTLIB_SAMPLE_UNATTENDED=1        # bash
```

With the value exactly `1`, an unelevated command that requires elevation (Direct local-volume verbs on Windows and
`exclude-defender`, `VolumeAccuracy` on Windows, and the Watch index verbs `scan`, `watch`, `rescan` and `journal`, whose broker would otherwise
prompt; a `--producer walk` run of those verbs requires none, except `journal` with `--maximum-size`) shows no dialog, requests no elevation, prints one line saying it is running unattended and elevation was
skipped, prints the manual-elevation fallback, and exits with code 1, the same code as a declined prompt. Commands that
require no elevation, such as a Direct `--source dump` scan, a Watch `cache` listing, Watch `elevation-status` or a
Watch `scan --producer walk`,
bypass the unattended elevation guard and run normally without prompting or exiting 1 from skipped elevation.
For an already elevated Direct or `VolumeAccuracy` process, the variable does not affect the elevation decision. An
elevated or `--producer walk` Watch run that is watching uses the variable to limit the watch to ten seconds when `--seconds` is omitted.
Both samples and `VolumeAccuracy` skip an otherwise applicable exit pause when unattended, including an already
elevated Direct `--source dump` run in its own unredirected console when the value is `1`. Any other value, or no
variable, means the attended behavior. The MFTLib library has no such switch.

While unattended:

- use `.\scripts\run-coverage.ps1 -NonInteractive` for coverage; it skips the tests that need administrator rights;
- run the non-admin suite with `dotnet test MFTLib.Tests/MFTLib.Tests.csproj -c Release -p:Platform=x64 --filter "TestCategory!=RequiresAdmin"`;
- record anything that genuinely needs elevation (a volume or broker smoke) as an attended gap in the report, and
  never retry it in a loop.
