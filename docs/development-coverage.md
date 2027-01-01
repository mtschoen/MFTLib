# Coverage procedures

CI gates coverage only in the nightly run (the `windows-coverage` and `linux-coverage` jobs); on pull requests and merge-train pushes the `core` job runs `scripts/run-tests-core.sh --coverage` (advisory managed coverlet over the core selection on whichever system it lands on, never failing on a figure), ordinary main pushes run it without `--coverage` (no instrumentation and no advisory status), and the `windows` and `linux` jobs never instrument ([nightly coverage](quality-gates.md#nightly-coverage-and-dump-file-tests)). The scripts below are the nightly commands and the local coverage procedure.

### Test coverage

**Managed (C#):** Run `scripts/run-coverage.ps1` - builds, runs all tests (including admin with UAC prompt), and reports coverage:
```powershell
pwsh -NoProfile -File .\scripts\run-coverage.ps1                  # full run with admin tests (UAC prompt)
pwsh -NoProfile -File .\scripts\run-coverage.ps1 -NonInteractive  # skip admin tests (CI / headless)
```

The Windows coverage parents use PowerShell 7 (`pwsh`). Both delegate child execution to `scripts/coverage-child.ps1`; `scripts/coverage-log.ps1` owns incremental log reading. The launcher passes target, argument vector, working directory, log/marker paths, and environment as JSON data. An elevated run opens a visible UAC console and streams its log to the waiting parent. The child writes its exit code to a temporary marker and renames it into place on completion, including terminating-error paths. The parent also checks process liveness and exit status; an exited process without valid completion is a failed run.

Managed admin tests retain `TestCategory=RequiresAdmin`, merge the non-admin `coverage.json`, and write Cobertura. The child explicitly receives `VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000`. A failed admin child fails coverage even when `coverage.xml` exists; reporting is skipped and `admin-test-output.log` plus coverage intermediates remain for diagnosis. A successful run cleans the managed intermediate log and reports as before. `-NonInteractive` runs non-admin tests directly and never launches an elevated child.

Run `pwsh -NoProfile -File scripts/test-native-coverage-elevated.ps1` for both callers' offline regression checks and non-elevated fixture-child smokes. These checks do not run live-volume tests or UAC. Native `-NoElevation -ForceNonAdmin -TargetScript <fixture>` exercises the same shared protocol. Native `-TimeoutSeconds` remains a warning threshold while the child is alive, and `-HeartbeatSeconds` remains evaluated at two-second polling granularity. Logs are drained through the last unterminated line before completion is reported.

The nightly Windows coverage publisher validates coverage before posting `pr-crew/coverage`.
A drop of more than 10 percentage points from the latest successful main-line
coverage status, or zero covered executable lines in a tested namespace, posts
a nonnumeric error status and fails the publishing step. Failed collection,
missing/malformed reports, and unavailable baseline lookup also fail closed.
The baseline follows main's first-parent history (up to 100 commits), using
the latest successful coverage status on the nearest measured commit; it is
not a hard-coded percentage. Only nightly statuses (`N% line coverage`) count as a baseline, so the baseline a nightly reads is the previous nightly's measurement; the advisory pull request selection statuses (`tools/post_advisory_coverage.py`) are skipped. The tested namespace checks cover MFTLib,
MFTLib.Index, MFTLib.NativeInterop, SampleProgram.Direct, SampleProgram.Watch, Benchmark, VolumeAccuracy, and MFTLibTestExtensions; extend that list
and its regression fixtures when adding another tested executable namespace.

MFTLibTestExtensions is additionally required to have complete line, branch, and
executable-method coverage. The publisher checks the assembly's raw Cobertura
line hits, branch counts, and method records; partial coverage, absent evidence,
and malformed evidence fail closed even when aggregate coverage would pass.

Attach the coverage artifact (managed TRX plus commit.txt). Each coverage run copies its
TRX file (the `<Counters>` element carries total, passed, failed, skipped) and writes
`commit.txt` (`git rev-parse HEAD`) into the directory the artifact already uploads,
`MFTLib.Tests/coverage-report/` on Windows and `coverage-report/` on Linux. Both are
deleted before the test run, and the job fails if git exits nonzero. Windows copies the
non-admin pass only.

Canonical managed coverage measures the shipping flavour only (`QueryTestInstrumentation=false`, with `MFTLIB_EXPECT_QUERY_TESTS=0` set in `scripts/run-coverage.ps1` and `scripts/coverage-linux.sh`). The companion (`scripts/test-query-instrumentation.ps1` on Windows, `scripts/coverage-linux.sh --query-instrumentation-only` on Linux) runs with `-p:CollectCoverage=false` and writes `query-instrumentation.trx` into the same report directory after shipping coverage (and Linux `gcovr` reporting) has finished; initial cleanup in both coverage scripts clears any stale `query-instrumentation.trx`, and companion results are never merged into Cobertura or `TEST-REPORT.md`.

Run `pwsh -NoProfile -File scripts/test-coverage-status.ps1` for the offline
publisher regression checks. On a rejected run, inspect the `windows-coverage`
artifact: `MFTLib.Tests/coverage.xml`, `MFTLib.Tests/coverage-report/`, and
`MFTLib.Tests/coverage-run.stdout.log` plus `coverage-run.stderr.log`. Collection
output is captured raw and printed after the child exits. Preserve the artifact
and rerun CI to distinguish a transient measurement failure from a reproducible
drop. An error is not a trusted low-coverage reading and still blocks the gate.
The publisher guard does not repair hit collection or change the admin coverage
merge path. The known cause of a passing run with missing hits is vstest killing
the test host 100 ms after the run ends: coverlet writes each module's hit file
from a ProcessExit handler, so a kill mid-flush leaves later modules partly or
wholly unrecorded (Benchmark 33.45%, SampleProgram.Watch 0%, every test green).
`run-coverage.ps1` (in its parent environment and child request data), `run-tests.ps1`, and `coverage-linux.sh` therefore set
`VSTEST_TESTHOST_SHUTDOWN_TIMEOUT`; `test-native-coverage-elevated.ps1` fails if `run-coverage.ps1` drops it, and
`test-coverage-status.ps1` fails if `run-tests.ps1` or `coverage-linux.sh` drops it. Setting that variable to `1` reproduces the signature locally.

`MFTLib.Tests.csproj` sets coverlet's `SingleHit`, so every coverage run records a
line or branch once instead of counting it. Coverlet's default recorder performs one
locked increment on a process-wide counter array per sequence point; with the suite's
class-level parallelism, threads running the same instrumented loops (name hashing
and folding, per character) contend for those cache lines and run several times
slower. The full Linux suite on a 16-core host took 66 to 83 seconds and a
name-pool growth scan exceeded its 10 second hang guard after burning 5.4 seconds
of CPU it needs 1.1 seconds for alone; with `SingleHit` the suite takes 42 seconds.
Every gate reads hits only as zero or nonzero, so the measurement is unchanged.
`test-coverage-status.ps1` fails if the project drops the setting.

**Native (C++):** Microsoft.CodeCoverage.Console via `scripts/native-coverage.ps1`:
```powershell
.\scripts\native-coverage.ps1           # cobertura XML output
.\scripts\native-coverage.ps1 -HtmlReport  # also generate HTML
```

Native coverage resolves `Microsoft.CodeCoverage.Console.exe` through `scripts/windows-tools.ps1` in the Visual Studio installation selected by the shared checked discovery. The executable must exist under `Common7/IDE/Extensions/Microsoft/CodeCoverage.Console`; a missing coverage component fails with its expected path. Ordinary builds and init require MSBuild, not the optional coverage component. `scripts/native-coverage.ps1` calls `scripts/build-windows.ps1 -Configuration Debug`, including restore, before instrumenting `MFTLib.Tests/bin/x64/Debug/net10.0/MFTLibNative.dll`. Debug|x64 links with `/PROFILE`; `Directory.Build.targets` copies the root native DLL and PDB into the test output. Collection uses `native-coverage.runsettings` (which disables dynamic native instrumentation via `EnableDynamicNativeInstrumentation=False` because `MFTLibNative.dll` is statically instrumented ahead of collection and dynamic hooking of unrelated child processes such as `csc.exe` is unnecessary) and passes no `--include-files` (with the instrumented DLL named there, the tool marks the module excluded and writes an empty report); `-HtmlReport` adds HTML reporting. `-TestFilter <expression>` adds `--filter <expression>` to the collected `dotnet test` run. After collection `Assert-NativeCoverageReport` requires well-formed Cobertura XML with exactly one `MFTLibNative` package, valid line and branch rates, and at least one line with hits; the empty report of issue 1067 fails it. Dot-sourcing the script defines that function and runs nothing else, so `scripts/build-windows.tests.ps1` calls it on fixture reports.

**Nightly native measurement:** The nightly `windows-coverage` job runs `scripts/native-coverage.ps1 -TestFilter 'TestCategory!=RequiresAdmin'` (step `Measure native coverage`) right after a successful Run coverage step. It builds Debug|x64, instruments `MFTLibNative.dll` with the real `Microsoft.CodeCoverage.Console` and collects every non-admin test, about 80 seconds of tests and no elevation, so a collector that excludes the instrumented DLL fails CI instead of passing with an empty report. The collector records no native branch data (`branch-rate` is a constant 1), so Windows native branch is not measured or gated. The outer 25-minute guard leaves 10 minutes beyond the 15-minute VSTest backstop for build, instrumentation and dump finalization, inside the 65-minute job limit. The `windows-coverage` artifact includes native test results (including any blame-hang dumps) under `MFTLib.Tests/coverage-report/native-test-results`, `native-coverage.cobertura.xml`, plus the native stdout and stderr logs, even on failure.

Linux native coverage builds with `-fprofile-update=atomic` (`MFTLIB_ENABLE_COVERAGE` only; the Release library and the Windows build are unchanged), so the gcov counters are atomic: the parser and the synthetic generator update them from several worker threads, and with plain counters lost updates made gcovr report lines that tests run as unhit, differently from run to run. CMake stops with an error when the compiler lacks the flag.

Linux native coverage (`scripts/coverage-linux.sh`) passes `--exclude-throw-branches` to `gcovr`, which drops the exception-unwind edge GCC adds to every call that may throw; `catch` bodies stay counted by line, function and branch.

**Coverage floor:** the nightly fails when a figure is below its own threshold in `tools/nightly-coverage-floors.json`, each about half a point under the figure measured when it was last raised: the combined managed line and branch, Windows native line, and Linux native line, function and branch. The combined managed figures count a line or branch as covered when either platform's tests ran it: both coverage runs write coverlet JSON (`MFTLib.Tests/coverage.json` on Windows, `coverage-report/managed/coverage.json` on Linux) and `tools/combine_coverage.py` merges them exactly by module, file, class, method and the five coverlet branch fields. Coverable generated `*.g.cs` stubs stay in the denominator on their applicable platform and combine via `/_/` deterministic-root and `obj/` build-output path normalization; only stubs unreachable on any platform (`[ExcludeFromCodeCoverage]`) and each platform's other-platform stubs (Coverlet `ExcludeByAttribute`) leave the denominator, and no hand-written file leaves the denominator. The Linux managed coverage run is a Release build, like the Windows one, so the IL offsets match; Debug-only assertions run in the nightly `windows-debug` job, and no managed source uses `Debug.Assert`. Both coverage jobs record their checkout root in `checkout-root.txt` beside `commit.txt`, and the combination fails closed when the reports do not line up (under 95 percent of methods on both platforms, or of shared methods with identical branch sets). Both platforms must compile with the same C# compiler, or methods whose IL differs count separately and the combined figure drops. The per-platform managed figures are published in `TEST-REPORT.md` and neither gated nor alerted on. A deliberately skipped Windows run leaves the combined figures not measured. `tools/coverage_floor.py` reads the figures from the artifacts of the two coverage jobs; a figure that is missing, unreadable or not a number fails closed, and the failure names the figure, its value and its threshold. Run it locally over unpacked artifacts: `python3 -B tools/coverage_floor.py --floors tools/nightly-coverage-floors.json --windows-artifact <dir> --linux-artifact <dir>` (`--windows-skipped` replaces the Windows directory). Pull requests and merge-train runs stay advisory and never fail on a threshold. Raise a threshold by editing its `threshold` entry in a pull request; the file also holds the last `recorded` figure, which `tools/coverage_decrease.py` compares with each night: drops of 0.1 points or more are reported, smaller ones are ignored, and the recorded figure keeps them from adding up unseen. Native figures are compared from the `(covered out of total)` counts in the report, not from the percentage printed to one decimal, so one line flipping is not a reported drop. Update `recorded` by hand when coverage rises on purpose ([quality gates](quality-gates.md#nightly-coverage-and-dump-file-tests)).

The USN journal tests need admin. Run `pwsh -NoProfile -File .\scripts\native-coverage-elevated.ps1`; from a non-elevated shell it self-elevates, runs `native-coverage.ps1` in a visible elevated console window that closes when the run ends, and streams results live to `native-coverage-elevated.log` at the repository root while the visible parent prints new log lines plus a heartbeat (every 30 seconds by default, configurable via `-HeartbeatSeconds` with a 2-second polling granularity). From an already elevated shell it runs `native-coverage.ps1` in process, with no child window, log file or heartbeat. Pass `-TimeoutSeconds <int>` (default 1800) to adjust the warning threshold when running on slower hardware (the parent warns but continues waiting as long as the child process remains alive).

**Coverage exclusions:** `[ExcludeFromCodeCoverage(Justification = "...")]` is allowed only on (1) a one-line public pass-through shim whose single call forwards to an internal member that has its own tests, such as the Windows-only entry points listed in [API decisions](api-decisions.md) ("Windows-only annotations sit on the member that reaches Windows"), or (2) a source-generated `LibraryImport` stub whose native call no automated test can safely invoke on any platform (owner ruling 2026-12-19, [issue 1580](/schoen/MFTLib/issues/1580), such as blocking modal dialogs or live desktop audio). Every use carries a one-line Justification naming the target or reason. Other-platform `LibraryImport` stubs use the internal `WindowsOnlyLibraryImportAttribute`, `PosixOnlyLibraryImportAttribute`, or `MacOsOnlyLibraryImportAttribute` markers filtered per host via Coverlet `ExcludeByAttribute` in `MFTLib.Tests/MFTLib.Tests.csproj` so each stub stays measured on its own platform and no hand-written file leaves the denominator. Never use coverage exclusion on a hand-written member with logic, a branch or a seam, and never to hide a gap.
