# CI and quality gates

## CI

Gitea Actions workflow at `.gitea/workflows/test.yml` defines five shared validation jobs on every PR and on push to `main` or to a `pr-crew/merge-train/**` branch (the merge train validates a batch there before landing it):

| Job id | Display name | Runner label | Switch | Runs |
| --- | --- | --- | --- | --- |
| `core` | `Test (core)` | `platform-agnostic-heavy` | none | The tests that behave alike on every operating system (`TestCategory!=OsSpecific`), once, on whichever runner picks the job up, the check that none of them was skipped, the operating-system-neutral tooling self-tests, and the advisory managed coverage |
| `windows` | `Test (Windows)` | `windows-latest` | `WINDOWS_CI` | The tests that need Windows (`TestCategory=OsSpecific`), the PowerShell and Windows-only tooling checks, the Windows package smoke, and the main-only post-clean check |
| `linux` | `Test (Linux)` | `ubuntu-latest` | `LINUX_CI` | The tests that need Linux (`TestCategory=OsSpecific`), and the checks of Linux-only scripts |
| `docs` | `docs` | `platform-agnostic-light` | none | `AgentInstructionsTests` |
| `linux-package` | `linux-package` | `ubuntu-latest` | `LINUX_CI` | The Release linux-x64 library, its Smoke tier and its package smoke |

This page names jobs by id. The `core`, `windows` and `linux` jobs exclude the `DumpFile` tests; the full coverage gates run only in the nightly `windows-coverage` and `linux-coverage` jobs ([nightly coverage](#nightly-coverage-and-dump-file-tests)). The report-specific jobs are described below. Branch protection on `main` requires the wildcard status context `*`, so every status check reported on a pull request must resolve as success or Skipped before merge, including `test / Test (core)`, `test / Test (Windows)`, `test / Test (Linux)`, `test / linux-package`, `test / docs` and `aislop / quality-gate` `(pull_request)`; no check is exempt.

The `docs`, `report-guard`, `coverage-floor`, `publish-report`, `nightly-alert` and `macos-alert` jobs run on `platform-agnostic-light`. Their shell steps use Bash, and jobs that run Python select the host interpreter through `PYTHON_COMMAND` (`scripts/run-tests-core.sh --host-environment`). `jq` is not available on Windows runners. `added-lines` stays on `ubuntu-latest` because `diff-cover` is baked only into the Linux runner image.

### The core job

Every step of the `core` job runs in Bash. A step that one system needs (`Setup MSBuild`, each native cache step) names that system through `runner.os`. The `Describe the runner` step publishes the system, its slug (`windows`, `linux` or `macos`) and its results directory `TestResults/<slug>` as outputs, and `PYTHON_COMMAND` (a Windows runner has `python` and no `python3`) in the environment.

`bash scripts/run-tests-core.sh` is the one entry point on every system. It reads `uname -s` and passes the core selection to that system's script: `scripts/run-tests.ps1 -Selection Core`, `scripts/run-tests-linux.sh --selection core` or `scripts/run-tests-macos.sh --selection core`; it fails with a message when that script does not exist. `--coverage` collects managed coverage. The scripts accept `Core`, `OsSpecific` and `All` (`core`, `os-specific` and `all`) and run `All` by default. `core` and `linux` build the native library separately, as do `core` and `windows`; when both land on one system they share a native cache entry.

`python3 tools/trx_outcomes.py skipped <TRX> tools/core-skipped-tests.txt` then fails the job when a core test was skipped, and lists each one with its skip message. A core test runs on every system, so a skip there hides a missing category or a runner that lacks something. Either mark the test `[TestCategory("OsSpecific")]`, or add its fully qualified name to `tools/core-skipped-tests.txt` followed by ` # ` and the reason. An entry without a reason fails the check.

The Windows job first parses every maintained script and runs the syntax gate's
offline regression suite. It then installs PSScriptAnalyzer 1.25.0 from PSGallery
and gates tracked `.ps1`, `.psm1` and `.psd1` files on
`PSAvoidAssignmentToAutomaticVariable`. An installation failure or a finding fails the job.
The Linux job runs runner-provisioned ShellCheck on tracked `.sh` and `.bash` files,
with diagnostics in the step log. Its advisory step tolerates a nonzero exit,
including a missing tool. These checks run before `id: changed-files`, including
on docs-only changes. The core, Windows, Linux and Linux-package jobs use `id: changed-files`
to control their build and behavioral steps. All four call
`bash scripts/ci-changed-files.sh`; Windows launches it from
PowerShell using runner-provisioned Git Bash. The adapter writes
`skip_build=true|false`, `pin_only=true|false` and one `run_<scope>=true|false` per
[path scope](#path-scopes) to `GITHUB_OUTPUT`. For a pull request it fetches the
base branch (unshallowing a shallow checkout) and diffs `FETCH_HEAD...HEAD` against their
merge base, so paths the base gained after the branch point never count; a missing
merge base selects the full run. On other events it selects the full run without inspecting Git.

`pin_only` is true when every changed path is exactly `.aislop/fork-commit`, an aislop
pin bump. The `docs` job also runs the adapter and skips its test step on
`pin_only=true`, because the pin cannot change what it checks; the aislop workflow is
separate and still gates the pull request, skipping only its slow lint passes
([skipped lint passes](#aislop-gate-skipped-lint-passes)). A pin change together with any other path
leaves both `pin_only` and `skip_build` false and selects every tooling scope.
A docs-only change without the pin and every push leave `pin_only` false, so `docs` runs. The verdict
reads only the changed paths, never the title, author or label. A skipped step
leaves the job green, so the wildcard required status context on `main` still resolves.

`scripts/changed-files.sh` is the single executable classifier used by CI
and local preflight. It accepts newline-delimited repository-relative paths,
removes one terminal CR per record for CRLF input, and ignores empty records.
Matching is case-sensitive: only `.aislop/fork-commit`, nonempty paths under
`docs/`, and root filenames with a nonempty stem ending in `.md` qualify.
Literal spaces are
preserved. Backslashes, absolute paths, leading or interior dot and dot-dot components, empty path
components, trailing separators, and control characters are rejected rather
than normalized into allowed paths. `README.md` and `docs/UPPER.MD` qualify;
`README.MD`, `Docs/page.md`, `nested/README.md`, and `docs\page.md` do not.
Whitespace-only records do not qualify. Git-quoted unusual names can
conservatively cause full execution.

Skipping requires a successfully inspected, nonempty, entirely allowed path
set on a pull request. Empty input, missing references, and failed
fetch/diff commands run the jobs in full. Output from
a failed inspection is never classified, even if it contains allowed paths.
An unwritable Actions output file fails the detector step. With a valid
skip decision, compilation, test, and package steps are skipped and the
four jobs finish green with their status checks present. Workflow-level
`paths` and `paths-ignore` filters are avoided because they leave required
status checks pending permanently on Gitea (issue 36895).

### Main-push reuse of a merge-train result

A push to `main` never skips its run (owner ruling), but its jobs can report the result of an identical tree that already passed. The detector step (`scripts/ci-changed-files.sh`) calls `tools/verified_tree.py` on a push to `main` only. With the `CI_REPORT_TOKEN` secret it lists the newest 200 Actions runs, takes the newest completed `test.yml` run of each `pr-crew/merge-train/**` push, and finds one whose commit's tree equals `HEAD^{tree}` exactly. The run is reused only when it concluded `success` and its `core`, `windows`, `linux`, `docs` and `linux-package` jobs each concluded `success` (`tools/verified_tree.py` matches their display names), so a run with a job switched off is never reused. Pull request runs are never evidence, because path filtering may have skipped steps there, while merge-train runs execute every step.

The `core` job does not look up a reusable run when `TIMING_REPORT_SHA` is set. It runs in full so its test and upload steps can publish fresh test timings for `main`, as the artifact `ci-timings-core-<slug>`; merge-train runs do not publish that artifact. The other jobs can still reuse the result.

On reuse the detector writes `verified_run=<run id>`, `skip_build=true` and every `run_<scope>=false`, so the existing step guards skip the build, tests and tooling self-tests, and the `docs` test step guards on `verified_run == ''`. Every job still concludes `success` and posts its own status on the main commit, so the wildcard required context sees the same statuses; the step log names the reused run, or says why nothing was reused. The main-only `Verify post-clean initialization (destructive)` step and the `Setup MSBuild` step it needs run whether or not a run was reused, because no merge-train run executes that check. An API, git or Python failure, no match, a differing tree (including a tree that differs only in `TEST-REPORT.md`), a failed or cancelled or skipped job, or an empty token runs every step. Main pushes post no coverage status, and `TEST-REPORT.md` and the nightly comparisons come from the nightly run, which this never touches. `tools/test_verified_tree.py` pins each refusal with a faked forge client.

### Path scopes

On a pull request, tooling self-tests are selected by their inputs. The
same classifier, run as `bash scripts/changed-files.sh --path-scopes`, prints
the selected scopes one per line. Each rule in its
`changed_files_path_scope_rules` table pairs a fixed, case-sensitive path or
glob (`*` also matches `/`) with the scope it selects, `all`, or `none`. A
path collects the scopes of every rule it matches. A path that matches no rule
and is not a docs-only path selects every scope, as does an unsafe path (the
rejections above) or an empty path set. The exact aislop pin path selects no scopes
on its own and every scope when another path also changes. Docs-only paths select
nothing, except `CHANGELOG.md`, which selects `release-offline`.

The adapter writes `run_<scope>` with `-` replaced by `_`. The value is
`false` only when the inspection and all three classifications succeeded and
the scope was not selected; `skip_build` never overrides a selected scope (a
tracked `docs/Example.csproj` still selects `build-script`). A failed fetch,
diff or classification writes
`skip_build=false`, `pin_only=false` and every
`run_<scope>=true`. Tooling steps with a path scope are guarded by
`steps.changed-files.outputs.run_<scope> != 'false'`, so a missing output
also runs the step. Main pushes and merge-train pushes execute all tooling
self-tests and the pull request product suites as a backstop for missed inputs.
Build, test, package, upload, status and post-clean steps keep the
`skip_build` guard, so every non-docs change still builds and runs the
managed and native test suites.

Changes to `.gitea/workflows/*`, `scripts/changed-files.sh`,
`scripts/ci-changed-files.sh`, `tools/ci-preflight.sh`,
`scripts/ci-preflight.tests.sh` and `scripts/ci-preflight.tests.*.sh` select every scope. Paths under
`MFTLib/`, `MFTLib.Tests/`, `MFTLibTestExtensions/`, the three sample
directories, `Benchmark/`, `VolumeAccuracy/` and `ExternalAnnotations/`, plus
`scripts/package-smoke/Directory.Build.props`, `Program.cs` and
`packages.lock.json`, `MFTLib.sln.DotSettings`, `.plan` and
`.maintenance.json`, are known and select no scope
by themselves. Paths under `MFTLibNative/` select `native-build-cache`. A project file under them still selects its scopes below; any
other file under `scripts/package-smoke/` (such as `Notes.txt`) is unknown
and selects every scope.

Each scope's inputs are the script under test, its test script, what it
dot-sources or runs, and the tracked files it reads, found by reading each
test script's `.`/`source` lines, invocations and `Join-Path $sourceRoot`
or `$PSScriptRoot` reads. Fixture files a test writes into a temporary
directory are not inputs.

| Scope (output) | CI steps | Inputs |
| --- | --- | --- |
| `preflight-tests` (`run_preflight_tests`) | Core Test the CI preflight dispatcher; Windows Test the post-clean verification script | the all-scope files above (the suite sources the dispatcher and classifier and reads `test.yml` and `aislop.yml`; the workflow check also reads `macos-tests.yml`), `scripts/ci-post-clean-destructive.ps1`, `ci-post-clean-destructive.tests.sh`, `tools/check_workflow.py`, `tools/workflow_steps.py`, `tools/workflow_core.py`, `tools/test_check_workflow.py` |
| `build-script` (`run_build_script`) | Windows Test Windows build script | `scripts/build-windows.ps1`, `build-windows.tests.ps1`, `build-windows.companion.tests.ps1`, `build-windows.native-coverage.tests.ps1`, `build-windows.release-caller.tests.ps1`, `build-windows.project-contract.tests.ps1`, `build-windows.native-items.tests.ps1`, `build-windows.assertion-helpers.tests.ps1`, `windows-tools.ps1`, `test-assertions.ps1`, `coverage-child.ps1`, `coverage-log.ps1`, `native-coverage.ps1`, `run-coverage.ps1`, `run-tests.ps1`, `test-query-instrumentation.ps1`, `tools/query_instrumentation_trx.py`, `tools/test_query_instrumentation_trx.py`, `release.ps1`, `Test-ReleasePackages.ps1`; `init.ps1`, `init.sh`, `MFTLib.sln`, `Directory.Build.props`, `Directory.Build.targets`, `MFTLibNative.Linux.props`, `native-coverage.runsettings`, every `*.csproj` and `*.vcxproj` |
| `aislop-tests` (`run_aislop_tests`) | Windows Test pinned aislop checkout gate | `scripts/ci-aislop.ps1`, `ci-aislop.tests.ps1`, `test-assertions.ps1`, `.gitignore` |
| `coverage-child` (`run_coverage_child`) | Windows Test shared coverage child runner | every `scripts/**` file ending `.ps1`, `.psm1`, `.sh`, `.bat` or `.cmd` in any letter case (selected by `scripts/changed-files.sh`; the test exercises `coverage-child.ps1`, `coverage-log.ps1`, `run-coverage.ps1` and `native-coverage-elevated.ps1`) |
| `coverage-status` (`run_coverage_status`) | Windows Test coverage status guard | `scripts/coverage-status.ps1`, `test-coverage-status.ps1`, `test-assertions.ps1`, `run-coverage.ps1`, `run-tests.ps1`, `coverage-linux.sh`; `MFTLib.Tests/MFTLib.Tests.csproj` |
| `generate-test-report` (`run_generate_test_report`) | Core Test summary report generator, Test the coverage decrease tool, Test the coverage floor tool, Test the coverage combiner | `tools/generate_test_report.py`, `tools/test_generate_test_report.py`, `tools/coverage_decrease.py`, `tools/test_coverage_decrease.py`, `tools/coverage_floor.py`, `tools/test_coverage_floor.py`, `tools/combine_coverage.py`, `tools/test_combine_coverage.py`, `tools/native_line_coverage.py`, `tools/nightly-coverage-floors.json` |
| `release-offline` (`run_release_offline`) | Windows Test offline release guards | `scripts/test-release-offline.sh`, `test-release-package-validation.ps1`, `test-release-package-validation.fixtures.ps1`, `test-release-package-validation.native-integration.ps1`, `test-release-package-validation.assembly-metadata.ps1`, `test-release-package-validation.native-inspection.ps1`, `test-release-package-validation.package-entries.ps1`, `test-release-notes.ps1`, `Test-ReleasePackages.ps1`, `QueryInstrumentationMetadata.cs`, `WindowsNativeInstructions.ps1`, `windows-tools.ps1`, `release.ps1`; `CHANGELOG.md` |
| `init` (`run_init`) | Linux Test Linux init; Linux Verify Linux init Release x64 output | `init.ps1`, `init.sh`, `init.bat`, `scripts/build-windows.ps1`, `windows-tools.ps1`, `build-linux.sh`, `scripts/init.tests.sh` |
| `sync` (`run_sync`) | Linux Test the consumer sync script | `scripts/sync_consumers.sh`, `sync_consumers_*.sh`, `sync_consumers.tests.sh`, `sync_consumers.tests.*.sh`, `mftlib_submodules.sh`, `expected_consumers.sh`, `expected_consumers.txt`, `auto_bump_pull_request.sh`, `consumer_inputs.sh`, `consumer_inputs.txt` |
| `linux-package-tests` (`run_linux_package_tests`) | Linux package Test Linux native acceptance checks | `scripts/check-linux-native.sh`, `check-linux-native.tests.sh` |
| `init-pester` (`run_init_pester`) | Windows Test init.ps1 in process (Pester) | `init.ps1`, `init.bat`, `scripts/init.tests.ps1`, `scripts/test-init-pester.ps1`, `scripts/windows-tools.ps1` (the suite dot-sources `init.ps1`, which loads the Windows helper before mocks are installed; Pester is runner-provisioned) |
| `benchmark-report` (`run_benchmark_report`) | Windows Test benchmark report tooling; Linux Test the benchmark report workflow | `scripts/benchmark-quiet-gate.ps1`, `benchmark-report-capture.ps1`, `benchmark-report-issue.ps1`, `benchmark-report-refresh.ps1`, `benchmark-report.tests.ps1`, `test-assertions.ps1`, `benchmark-report-workflow.tests.sh`, `publish-test-report-summary.sh`; the workflow test also reads `benchmark-report.yml`, `aislop.yml`, `sync-consumers.yml` and `test.yml`, all under the all-scope `.gitea/workflows/*` |
| `nightly-alert` (`run_nightly_alert`) | Core Test the nightly alert script | `tools/nightly_alert_issue.py`, `tools/test_nightly_alert_issue.py` |
| `added-lines` (`run_added_lines`) | Core Test the added-lines report script | `scripts/added-lines-report.sh`, `added-lines-report.tests.sh` |
| `verified-tree` (`run_verified_tree`) | Core Test the verified-tree lookup | `tools/verified_tree.py`, `tools/test_verified_tree.py` |
| `core-tools` (`run_core_tools`) | Core Test the core test entry point, Test the skipped-test check, Test the advisory coverage status | `scripts/run-tests-core.sh`, `run-tests-core.tests.sh`, `run-tests-linux.sh`, `run-tests-macos.sh`, `build-linux.sh`, `tools/trx_outcomes.py`, `tools/test_trx_outcomes.py`, `tools/core-skipped-tests.txt`, `tools/post_advisory_coverage.py`, `tools/test_post_advisory_coverage.py` |
| `linux-package-build` (`run_linux_package_build`) | Linux package Cache the native Release library, Build the Release library and run the managed Smoke tier, Check the library, Smoke test the package, Upload library artifact | everything the job compiles, runs or packs: `MFTLib/`, `MFTLib.Tests/`, `MFTLibTestExtensions/` (the Smoke tier project and its references), `SampleProgram.Direct/`, `SampleProgram.Shared/`, `SampleProgram.Watch/`, `Benchmark/`, `VolumeAccuracy/`, `ExternalAnnotations/`, `MFTLibNative/`, `NativeParseDemo/`, every `*.csproj`, `Directory.Build.props`, `Directory.Build.targets`, `MFTLibNative.Linux.props`, `scripts/build-linux.sh`, `check-linux-native.sh`, `smoke-package-linux.sh`, `native-build-cache-key.sh`, `QueryInstrumentationMetadata.cs`, `LICENSE.txt` and `README.md` (packed by `MFTLib/MFTLib.csproj`), and `scripts/package-smoke/Directory.Build.props`, `Program.cs` and `packages.lock.json` |
| `native-build-cache` (`run_native_build_cache`) | Linux Test the native build cache | `scripts/native-build-cache.tests.sh`, `native-build-cache-key.sh`, `build-linux.sh`, `build-windows.ps1`, `coverage-linux.sh`, `windows-tools.ps1`, `Directory.Build.props`, `Directory.Build.targets`, `MFTLibNative.Linux.props`, every file under `MFTLibNative/` (the test preprocesses and configures the native sources) |

The script syntax steps run before the detector and stay unconditional. The
Linux initialization check, which runs a real `./init.sh --build`, is guarded
by `run_init` (the `init` scope, owner ruling, 2026-12-07): on pull requests it
runs whenever `run_init` is selected (the `init` scope inputs, plus the
existing all-scope workflow/dispatcher/unclassified-path and diff-fallback
cases), and on a push to `main` unless the Linux job reuses a verified merge-train
result for the identical tree. No step exercises native code
alone: managed tests load the native library, Linux native line coverage comes
from the managed suite, and the package job runs the managed Smoke tier, so
native-relevant paths gate no product step separately; only the cache-key test, which preprocesses and
configures the native sources, selects on them (`native-build-cache`). The ordinary
query-instrumentation steps and `Smoke Windows NuGet native resolution` build and run
the product, so they keep the `skip_build` guard.

The nightly `windows-coverage` job's `Measure native coverage` step (25-minute bound inside the 65-minute job limit; about 80 seconds of tests plus the Debug build and instrumentation) runs `scripts/native-coverage.ps1 -TestFilter 'TestCategory!=RequiresAdmin'` after Run coverage: the real `Microsoft.CodeCoverage.Console` over an instrumented Debug|x64 `MFTLibNative.dll`, collecting every non-admin test (no elevation, no live volume, no UAC). It fails when the Cobertura report has no `MFTLibNative` package or no covered line, and it uploads `native-coverage.cobertura.xml` for the coverage floor below ([native coverage](development-coverage.md)). The collector records no native branch data, so there is no Windows native branch figure.

The `docs` job runs on every event and skips its test step only on `pin_only=true` pull requests and on a main push that reuses a merge-train result ([main-push reuse](#main-push-reuse-of-a-merge-train-result)). It cannot be scoped to fewer paths: `AgentInstructionsTests` reads the private-content rules over every tracked file, the tracked-path and script inventories, the workflows and the lock files, and builds `MFTLib.Tests` and its project references, so any changed path can change its verdict. Running on the fleet Linux runner image, it restores `MFTLib.Tests.csproj` with `dotnet restore --locked-mode`, performs a managed-only build (`dotnet build MFTLib.Tests/MFTLib.Tests.csproj -c Release -p:Platform=x64 --no-restore`), and executes `AgentInstructionsTests` to verify character budgets, document link integrity, scanner and consumer-sync server context, maintained-tool inventory completeness and metadata, and tracked-content portability. Because `AgentInstructionsTests` requires no native code and `Directory.Build.targets` copies `MFTLibNative` only when present, the job remains fast and cheap while ensuring docs changes are validated.

The `linux-package` job is scoped by the `linux-package-build` path scope: a pull request whose paths are all outside the build's inputs (such as tooling-only changes) skips its native build, library checks, package smoke and artifact upload while still running `check-linux-native.tests.sh` by its own scope. The general docs-only build skip still applies to pull requests, even when they touch `README.md`. The nightly run always runs every step; a main push does too unless it reuses a verified merge-train result for the identical tree.

The [maintained-tools inventory](maintained-developer-tools.md) names every
script's purpose, runner role and CI coverage. `scripts/test-script-syntax.ps1`
parses PowerShell and Bash without executing target bodies, and rejects unknown
script languages. `scripts/script-syntax.tests.ps1` proves invalid syntax fails,
new nested scripts are discovered and parse-only checks do not execute tools.
These steps use the Windows runner's existing PowerShell and Git Bash.

The `linux` job verifies the initialization output before its ordinary tests whenever
`run_init` is not false: on a main push unless the Linux job reuses a verified
merge-train result, and on a pull request when `run_init` is selected (`init` scope inputs,
all-scope changes, or diff fallback). It confirms `MFTLib.Tests.dll` is absent before running
`./init.sh --build`, checks for `MFTLib.Tests/bin/x64/Release/net10.0/MFTLib.Tests.dll`,
and runs `AgentInstructionsTests` once with Release/x64 and `--no-build` to verify
initialization produced the expected output. A pull request that skips this step
still runs `AgentInstructionsTests` through the `docs` job, which runs
`bash scripts/test-agent-instructions.sh` on every pull request except a pin-only one.

On merge-train pushes, the `windows` job checks for tracked changes in the original checkout after the build, tests and package smoke. On pushes to `main`, it runs `scripts/ci-post-clean-destructive.ps1`, the post-clean init verification (`git clean -ffxd`, `init.ps1` twice, `init.bat`, `init.ps1 -Build`, and a clean-tree check after each) described in [checkout maintenance](checkout-maintenance.md). Without reuse, the first check after `git clean -ffxd` detects tracked changes left by the build and tests in that checkout. With reuse, the merge-train run supplies the tracked-clean result for those steps; main still runs the destructive init sequence in its own checkout. Pull requests run neither check. These are step guards, not workflow-level `paths`, which leave a required check pending on Gitea (issue 36895).

The `windows` job also runs `scripts/test-init-pester.ps1` (Pester 6, one process, mocks) for the branch logic of `init.ps1`, guarded by the `init-pester` [path scope](#path-scopes). Pester 6 is a checked, never installed, Windows prerequisite: a runner without it fails that step and is fixed at the service.

The Linux test job also runs `scripts/init.tests.sh` before the tests, guarded by the `init` [path scope](#path-scopes). These offline checks run `init.sh` against command doubles and run on pull requests. They are separate from the Windows main-push-only post-clean verification and the Linux real-build initialization check.

The Windows job runs `bash scripts/test-release-offline.sh`, which runs
`scripts/test-release-package-validation.ps1` and `scripts/test-release-notes.ps1`,
before the tests when `run_release_offline` is not false. `ci-preflight.sh --all` runs the same bundle as `release-offline`.
These offline checks reject incomplete release packages and verify that a
failed GitHub tag push stops before GitHub release creation; they also retain
the release-note extraction and UTF-8 encoding checks.

The `core` and `windows` test steps run `scripts/run-tests.ps1` with no guard of their own, bounded by the job limit. The nightly `windows-coverage` job's `Run coverage` step waits for `scripts/run-coverage.ps1` in one-minute slices and prints one heartbeat line per minute with the elapsed time, so the step is never silent. Its guard is 20 minutes (1,200 s): the slowest completed run on the loaded shared Windows runner took 461 s, the runs killed by the former eight-minute guard were 92 to 99.8 percent done (an estimated 500 to 600 s), and doubling that gives 1,200 s. The nightly job's 65-minute limit leaves 20 minutes outside the combined 20- and 25-minute coverage guards for the rest of the job, including artifact upload. The guards are ceilings for a loaded runner, not progress checks. The ordinary `Run query instrumentation tests` step has no guard of its own beyond the job limit.

After its tests have built Release/x64, the Windows job runs
`scripts/smoke-package-windows.ps1`. It verifies Windows package-native resolution in
ordinary build and RID-less publish outputs using an isolated PackageReference consumer
and an empty package cache. The step follows the existing `skip_build` condition.
The smoke also validates the selected package's Windows imports and plain-x64
instruction baseline, then runs the real AVX2 negative-control regression.

The `linux-package` job builds the Release linux-x64 library, runs `scripts/check-linux-native.sh` on it and smoke-tests the packed library through `scripts/smoke-package-linux.sh`; the release rebuilds the library in WSL from its validated release commit ([Linux package](linux-package.md)).

Windows jobs, and the `core` job when a Windows runner picks it up, run on a host-mode runner, where toolchains are provisioned on the host: no `actions/setup-*` step belongs in a job that runs on it (`microsoft/setup-msbuild` only locates MSBuild and is allowed). The `linux`, `docs` and `linux-package` jobs, and the `core` job on a Linux runner, use the fleet's Linux runner image. The image supplies CMake, Ninja, gcovr, .NET SDK 10, g++, gcov and make; workflows do not install those tools. The runner sets `--ulimit nofile=65536:65536` for each container.

Keep `pwsh` on the runner account's PATH and configure `DOTNET_INSTALL_DIR` at the runner service, never through workflow bootstrap steps. Use amd64 MSBuild and the shared Windows build script. Keep coverlet's comma-separated include filter in the project file rather than passing it through PowerShell. Compute file hashes in the shell because `hashFiles()` can evaluate empty on this runner. Every workflow upload uses the pinned `ChristopherHX/gitea-upload-artifact` action, because `actions/upload-artifact@v3` uploads are not listed by this Gitea deployment's artifacts REST API, which pr-crew reviews read.

## Core and operating-system selections

The suite splits into two selections:

- **Core:** `--filter 'TestCategory!=OsSpecific'`. The same set of tests on Windows, Linux and macOS; none is
  skipped because of the operating system.
- **Operating-system-specific:** `--filter 'TestCategory=OsSpecific'`. Each test runs only on the systems its
  condition names.

A test bound to one operating system declares it with `[OSCondition(...)]` and carries `[TestCategory("OsSpecific")]`,
each on the method, or on the class when every test in it is bound. The body never checks the operating system
to call `Assert.Inconclusive`. A skip for a host capability (processor count, administrator rights, symbolic-link
privilege, an NTFS temporary directory) stays `Assert.Inconclusive`; a test that is also bound to one operating
system carries both attributes as well. A test that runs and asserts on every system is a core test and carries
neither, even when its expected values differ by system.

`OsSpecificCategoryGuardTests` reads the compiled test assembly by reflection and fails with the name of every test
that has one of the two attributes without the other.

## Nightly coverage and dump-file tests

The full coverage gates and the tests that write MFT dump files run in the nightly run; pull requests and merge-train pushes run the core selection with advisory managed coverage only, and ordinary main pushes run the same selection without coverage instrumentation (owner direction, issue 1292).

| Event | Jobs | Test command |
| --- | --- | --- |
| Pull request, merge-train push | `core`, `windows`, `linux`, `docs`, `linux-package`; `report-guard` and `added-lines` on pull requests | Core `scripts/run-tests-core.sh --coverage`: `TestCategory!=OsSpecific` and this system's exclusions, with advisory managed coverlet (below). Windows `scripts/run-tests.ps1 -Selection OsSpecific -NoCoverage`: Release x64 with `--filter "TestCategory=OsSpecific&TestCategory!=RequiresAdmin&TestCategory!=DumpFile"`. Linux `scripts/run-tests-linux.sh --selection os-specific`: the Release native library with `--filter "TestCategory=OsSpecific&FullyQualifiedName!~UsnJournalSyntheticTests&TestCategory!=DumpFile"`. No native coverage, no gcov. |
| Main push | `core`, `windows`, `linux`, `docs`, `linux-package` | The same selections; the core runs without `--coverage` and posts no advisory coverage status. |
| Nightly schedule (05:23 UTC), manual dispatch | `windows-coverage`, `windows-debug`, `linux-coverage`, `coverage-floor`, `docs`, `linux-package`; `publish-report` on main; `nightly-alert` on the schedule | `scripts/run-coverage.ps1 -NonInteractive` and `scripts/coverage-linux.sh`: every non-admin test, `DumpFile` included, with managed and native coverage (`gcovr --exclude-throw-branches`), then the Linux query-instrumentation companion. |

The main push is never skipped and path filtering applies to pull requests only. `workflow_dispatch` runs the nightly jobs by hand on any branch; only a dispatch on main publishes `TEST-REPORT.md`, and only the schedule files the alert issue.

**Nightly Debug job (`windows-debug`, issue 1301).** One job builds Debug|x64 once through `scripts/build-windows.ps1 -Configuration Debug`, runs `dotnet test MFTLib.Tests/MFTLib.Tests.csproj -c Debug -p:Platform=x64 --no-build --filter 'TestCategory!=RequiresAdmin' --blame-hang-timeout 15m -p:CollectCoverage=false` (the `run-coverage.ps1 -NonInteractive` selection: `DumpFile` included, no Smoke or class filter, no instrumentation, no elevation, no live volumes), then runs the JetBrains inspection under the Debug configuration (below). It exists because Debug-only asserts, crashes and `#if DEBUG` code never run in the Release jobs (issue 1297 was found only by a hand-run Debug coverage script). It shares the nightly switches: `WINDOWS_CI` and `NIGHTLY_CI` as for `windows-coverage`. It feeds `nightly-alert` (a failed or cancelled run files the alert issue) and is not an input of `publish-report` or of any coverage status. Its TRX and inspection report are uploaded as the `windows-debug` artifact, also on failure.

**Debug abort dialog.** A Debug `abort()` in the static Debug CRT (`/MTd`, as in `MFTLibNative.vcxproj`) shows a blocking "Debug Error" dialog in an interactive session. The runner is a service in session 0 with a non-interactive window station, running as the non-elevated `gitea-runner` account. A probe DLL built `/MTd` and driven from `pwsh -NonInteractive` on that runner exited with code 3 in about half a second for `abort()` and for `assert()`, with no window (run 74747 on 2026-12-15). In an interactive desktop session the same `abort()` blocked on the dialog until the probe was killed, so the job's guarantee is the runner's session, not process-local suppression, and the job needs no production code for it. Local interactive timings for `assert()` and `_ASSERTE` are not evidence (a person may have ended those dialogs), and the runner exit times are the only ones the guarantee rests on. Running the job in an interactive desktop session (a runner moved to a logged-in session) can block on that dialog; `--blame-hang-timeout 15m` and the job limit then fail the run.

**Debug inspection.** The job's `Inspect the Debug build (JetBrains InspectCode)` step runs one mixed-language `jb inspectcode MFTLib.sln --no-build --no-updates --swea` pass with `--properties=Configuration=Debug;Platform=x64`, scoped to the project lists in `.aislop/config.yml` (`lint.csharp.jbProjects` plus `lint.cpp.jbProjects`; `scripts/ci-preflight.tests.sh` pins the workflow list against the config), a fresh cache directory under `RUNNER_TEMP` and `--severity=SUGGESTION` as the coarse floor. It reads the Debug build from the step before and compiles nothing. The step runs even when the tests failed, then parses the XML report with the PowerShell XML parser and fails on a nonzero exit, a missing or malformed report, or any finding at C# WARNING and above or C++ SUGGESTION and above (the floors of the aislop gate); it prints each as an error annotation. The report is uploaded with the TRX. This covers Debug-only code (`#if DEBUG`), which the Release gate cannot see, and is not an aislop scan: the `aislop / quality-gate` job keeps its own Release build and pass, and pull requests still skip InspectCode by tier. A clean report means zero in-scope findings; a Debug-only C# finding appears in this pass and not in a Release pass, and a native finding appears in both.

**`DumpFile` category.** `[TestCategory("DumpFile")]` marks tests that create or write an MFT dump or NTFS image file. Tag the class only if every test does so, including through shared setup or helpers; otherwise tag the file-writing methods. Writers include `MftDumpFixture.WriteFile`, `NativeTestHooks.ParseImageFile`, `SyntheticNtfsImage.Write`, `FragmentedNtfsImage.Write*`, `FixtureVolume.Parse`, `MftFixture.Generate`, `MftVolume.GenerateSyntheticMFT`, and the `mft-enumeration` and `native-timings` benchmark tests that generate a synthetic dump. A temporary directory alone does not count. Neither do missing-path tests, memory-only `NativeTestHooks.ParseImage` calls, or tests that only write `.mlix` index blocks. The `linux-package` job's Smoke tier keeps the `Smoke`-tagged dump tests on pull requests on purpose: that job checks that the packed native library loads a dump file.

The Windows package consumer also writes a small dump to check that the native library loaded from the package can read it, from both the build and publish outputs.

**Coverage status.** The nightly `windows-coverage` job validates its measurement against the latest successful main-line `pr-crew/coverage` status ([coverage procedures](development-coverage.md)) and posts it on the commit it measured, so the comparison is effectively night against night. Nightly baselines read only nightly statuses (`N% line coverage`).

**Advisory pull request coverage.** On pull requests and merge-train pushes (`refs/heads/pr-crew/merge-train/**`), the `core` job collects coverlet Cobertura over the core selection (managed code only; no `DumpFile`, `OsSpecific` or native coverage), on whichever system it runs, and `tools/post_advisory_coverage.py` posts `pr-crew/coverage` from that measurement as `N% line coverage (pull request selection, <system>)`, with line and branch figures in the job summary. The system is named because platform-specific code makes the figure differ between Windows, Linux and macOS: compare two figures only when they name the same one. The posted status is always success. When the tests failed or the measurement cannot be read it says `coverage unavailable: <cause>`, because the merge train waits for a terminal status on its batch commit. A failed delivery is logged without failing the job. On Linux, `scripts/run-tests-linux.sh --coverage` drops the report and still succeeds when coverage collection failed but the TRX shows that every test passed, as `scripts/run-tests.ps1` does on Windows. Ordinary pushes to `main` collect no coverage and skip the publisher: no carried-forward percentage, placeholder status, or synthetic receipt is posted on `main`. Because `pr-crew`'s advisory coverage reader walks the newest 10 commits on `main` (with a 14-day freshness check), triage or diagnostics may emit advisory warnings between nightlies or after bursts of more than 10 commits without a nightly run; nightly's own baseline reader in `scripts/coverage-status.ps1` is separate and walks up to 100 first parents for nightly-format statuses only.

**Added-lines report.** On pull requests the `core` job uploads its coverlet Cobertura file (`pull-request-coverage`), and the `added-lines` job (on `ubuntu-latest`, for the image's `diff-cover`) checks out with full history, downloads it and runs `scripts/added-lines-report.sh`: it rewrites the filenames, which coverlet records under a drive or directory of the measuring machine, to repository-relative slash paths and points `<source>` at the checkout, then runs `diff-cover <normalized.xml> --compare-branch <merge base> --show-uncovered --format markdown:<file>`, whose markdown lists the executable lines the pull request adds or changes that the core run left uncovered. The job summary carries it and names the system that measured; lines that only another system or an `OsSpecific` test reaches are listed as uncovered. It is advisory and never fails: each step tolerates failure and the script exits 0, stating a missing tool, artifact or base in the summary. `diff-cover` 12.0.0 is a prerequisite pinned in the Linux runner image, never installed by a workflow step.

**Nightly coverage floor.** The `coverage-floor` job runs after `windows-coverage` and `linux-coverage` in every nightly and manual dispatch (a skipped Windows run is skipped; a failed or cancelled coverage job is already a red nightly) and runs `tools/coverage_floor.py` over their artifacts. It fails when a figure is below its own threshold in `tools/nightly-coverage-floors.json`, or when a figure is missing, unreadable or not a number. Six figures are gated, each threshold about half a point under the figure measured when it was last raised: the combined managed line and branch (see below), Windows native line, and Linux native line, function and branch. Windows native line is counted from the class `<line>` elements of the native report (`tools/native_line_coverage.py`), not from its `line-rate` attribute, which collector 17.14 computes from method lines and 18.x from class lines. Windows native branch is not gated: the collector records no native branch data. The per-platform managed figures are published in `TEST-REPORT.md` and gated by nothing. Pull requests and merge-train pushes never run the job, so they never fail on a threshold. Each violation is one line naming the figure, its value and its threshold (`Linux native branch: 79.50% is below its threshold 80%`); the job prints them and passes them to `nightly-alert` as `FLOOR_FAILURES`, so the "Nightly test run failed" issue lists them under "Coverage below threshold".

**Combined managed coverage.** Both coverage jobs write coverlet's JSON beside the Cobertura file (`coverage.json` in the Windows artifact, `managed/coverage.json` in the Linux one). `tools/combine_coverage.py` merges the two exactly: a line is (module, file, class, method, line) and a branch is its method plus coverlet's `Line`, `Offset`, `EndOffset`, `Path` and `Ordinal`, and it counts as covered when either platform hit it, so "2 of 4" on each side may be 2, 3 or 4 of 4. Files are matched by repository-relative path, collapsing `obj/<platform>/<configuration>/` to `obj/` so generated sources align across platforms. Each job records its checkout root in `checkout-root.txt` beside `commit.txt`; every coverlet document must be under that root or `/_/` (the deterministic root for generated sources under `ContinuousIntegrationBuild`), and any other document is an error naming it. Coverable generated `*.g.cs` stubs stay in the denominator on their applicable platform; only stubs unreachable on any platform (`[ExcludeFromCodeCoverage]`) and each platform's other-platform stubs (Coverlet `ExcludeByAttribute`) leave the denominator, while no hand-written file leaves it (owner ruling 2026-12-19, [issue 1580](/schoen/MFTLib/issues/1580)). A source compiled into several assemblies stays one set of lines per assembly. The two reports must come from one commit, so both jobs write `commit.txt`; the Linux managed coverage run is a Release build (`-c Release`) so its IL matches the Windows Release build. A method present on one platform only, or on both with different branch sets (platform-specific code), counts separately; the floor job log prints how many methods and branches exist on one platform only and lists every method with different branch sets. The combined figures fail closed when fewer than 95 percent of the methods exist on both platforms, or fewer than 95 percent of the shared methods have the same branch set (a same-commit, same-compiler pair, run 75424, matched 3,417 of 3,417 methods and every branch set, while reports whose paths do not line up match none): that is a path or build problem and would otherwise lower the figure for a reason unrelated to tests. The two jobs must compile with the same C# compiler. When the Windows run is deliberately skipped (`WINDOWS_CI` off) the job prints `Combined managed figures: not measured, the Windows run was skipped`, gates nothing in their place and the report says the same; it never substitutes a one-platform figure. A Windows or Linux report that is missing, unreadable or from another commit fails the figures, naming the file.

To raise a threshold, edit that figure's `threshold` in `tools/nightly-coverage-floors.json` in a pull request; every figure has its own entry, and the file must keep exactly the six figures, each with `threshold` and `recorded`, as numbers from 0 to 100. Raise it only to a value the figure already clears. Compare floors with the nightly figures in [`TEST-REPORT.md`](../TEST-REPORT.md). Run `python3 -B tools/test_coverage_floor.py` after a change.

**Nightly decrease.** The `publish-report` job compares the generated report with main's previous nightly report and with the figures recorded in `tools/nightly-coverage-floors.json`, using `tools/coverage_decrease.py`. It flags the combined managed line and branch figures, and any native figure the report carries, that is 0.1 points or more below the baseline; a smaller drop is ignored. The comparison is exact decimal arithmetic: a drop of exactly 0.10 is reported and 0.09 is not. Because each night is compared with the previous one, ten successive drops of 0.09 would never be reported against it; the recorded figures do not move with the nights, so the same drops add up to 0.90 against them and are reported. Update a `recorded` figure by hand when coverage rises on purpose or a drop is accepted, in the same pull request that explains it. Before publishing the report, `tools/nightly_alert_issue.py decrease` files or comments on "Nightly coverage decreased". The decrease is advisory (a figure below its threshold is what fails); if notification fails, the previous report stays on main for the next comparison. The issue is closed by hand. The rejection of a drop of more than 10 points in the Windows measurement is unchanged.

**Nightly failure.** The `nightly-alert` job runs after every scheduled run on main. When a nightly job (including `coverage-floor`) failed or was cancelled, `tools/nightly_alert_issue.py` files the issue "Nightly test run failed" with the run link and any figures below their thresholds, or comments on it when it is already open; a nightly with no failed job comments on the open issue and closes it. It uses `CI_REPORT_TOKEN`. The red scheduled run and a nightly `pr-crew/coverage` error status remain visible as well. The `Test the coverage decrease tool` and `Test the coverage floor tool` steps (scope `generate-test-report`) run `tools/test_coverage_decrease.py` and `tools/test_coverage_floor.py`.

**Local preflight.** `bash tools/ci-preflight.sh --only core`, `--only windows` and `--only linux` run the pull request commands; `--only windows-coverage` and `--only linux-coverage` run the nightly ones, which `--all` and `--changed-from` never select.

## Compiler diagnostics

Managed builds treat `RCS1249` and `MSTEST0049` as errors. MSVC builds
`MFTLibNative` with `/W4 /WX` in both Debug and Release.

## Native build cache

The Windows and Windows coverage jobs (`windows-release`), the Linux and Linux-package jobs (`linux-release`), the core job (the entry of the system it runs on) and the Linux coverage job (`linux-coverage`) cache their native build output with
`actions/cache@v4`, so a run whose native inputs are unchanged restores the output and skips only the native build.
Everything else runs: managed builds, tests, coverage, checks and artifacts. The cache applies to every event type
(pull requests, main pushes, merge train, nightly); it is not path filtering.

Each job computes its key with `bash scripts/native-build-cache-key.sh <flavor>` (`windows-release`,
`linux-coverage`, `linux-release`; `windows-debug` is also accepted) inside the shared composite action `.gitea/actions/native-build-cache`, in the shell, because `hashFiles()`
can evaluate to an empty string on act_runner. The key hashes, in order: the flavor; the toolchain identity (the MSVC
toolsets and Windows SDKs found through `Get-WindowsVisualStudioInstallation` in `scripts/windows-tools.ps1`, or the
`g++ --version` and `cmake --version` banners); the tree hash `git rev-parse HEAD:MFTLibNative`; the blob hashes of
`Directory.Build.props`, `Directory.Build.targets`, `MFTLibNative.Linux.props`, `scripts/build-linux.sh`,
`scripts/build-windows.ps1`, `scripts/coverage-linux.sh`, `scripts/native-build-cache-key.sh` and
`scripts/windows-tools.ps1`; and, on Linux, the workspace path (CMake and gcov record absolute build paths, so the
coverage directory restores only at the same path). `vars.CACHE_EPOCH` is hashed for manual invalidation. The
list lives in `native_cache_key_files`; `scripts/native-build-cache.tests.sh` pins it, shows that each input, the flavor,
the toolchain and the epoch change the key, and, where `g++` exists, runs the compiler's dependency list over every
tracked native source. On Linux it also preprocesses the translation units with the compile commands CMake generates
for Release and Debug with coverage. Both checks reject non-system headers outside `MFTLibNative/`; neither inspects
Windows-only includes. Make-escaped dependency names (including names with spaces) fail these checks.

Windows Actions builds exclude `Microsoft.Cpp.x64.user.props` from `UserRootDir`: a runner's personal property sheet
is not a cache input. Local Debug and Release builds still import it when present. No Windows key is produced outside Actions
or when `CL` or `_CL_` supplies additional compiler options.

Linux cache keys are for the workflow's clean CMake configurations with `CXX=g++`. A different or unset `CXX`,
custom `CXXFLAGS` or `LDFLAGS`, GCC include/library/tool search overrides, or a CMake toolchain file or compiler/linker
launcher bypasses the cache. The key does not describe arbitrary local CMake arguments or system headers; retire keys
with `CACHE_EPOCH` when changing the runner image without changing the version banners.

The key is exact. The cache steps never use `restore-keys`: a prefix match would restore a binary built from different
sources and report `cache-hit` false while still leaving the files in place. Cached paths: Windows
`x64/Release/MFTLibNative.{dll,pdb,lib}` (jobs that share an entry must list the same paths in the same order, because `actions/cache` makes them part of its identity); Linux coverage `build/linux-coverage` (including any `*.gcda`, which the
script discards before testing); Linux release `build/linux/libMFTLibNative.so`. The post step saves only when the job succeeds, and an
exact hit is never saved again.

A successful restore with an exact hit passes one input to the build scripts: `-NativeOutputSupplied` for `run-tests.ps1`, `run-coverage.ps1` and
`build-windows.ps1`, `--native-output-supplied` for `run-tests-linux.sh`, `build-linux.sh` and `coverage-linux.sh`. The script validates the
restored files itself (Windows: dll, pdb and lib present and non-empty; coverage: library, `CMakeCache.txt` and a
non-empty `.gcno` note for every object in Ninja's library input list; release: the library) and skips only the native
step. Without a validated hit, Actions rebuilds coverage from an empty directory: a failed extraction can leave
up-to-date objects without their notes. Local builds without the supplied-output flag remain incremental. MSBuild's
incremental checks are not relied on, because restored timestamps and absent tlogs make them untrustworthy. A key
failure, a cache miss or a failed restore builds as before, and a bad cache entry can be retired by changing
`CACHE_EPOCH`. The Linux job's `init.sh --build` and the post-clean `init` step on main still build natively, because
they verify initialization itself.

## Query test instrumentation gate

`-p:QueryTestInstrumentation=true` (default `false` in `Directory.Build.props`) builds all seven managed projects into isolated per-project trees under `artifacts/query-tests/<Project>/{bin,obj,nuspec}/` (or `<MFTLibSmokeArtifactsDirectory>/query-tests/<Project>/` when `MFTLibSmokeArtifactsDirectory` is set) and appends `QUERY_TEST_INSTRUMENTATION` only to `MFTLib` and `MFTLib.Tests`. The companion reuses the job's already-built native binary (`x64/Release/MFTLibNative.{dll,pdb}` on Windows, `build/linux/libMFTLibNative.so` in ordinary Linux CI, `build/linux-coverage/libMFTLibNative.so` in Linux coverage), with SHA-256 verification of the copied native outputs. `ValidateQueryTestInstrumentation` in `Directory.Build.targets` (`InitialTargets`) rejects non-boolean values and rejects `QueryTestInstrumentation=true` under full MSBuild or on `MFTLibNative.vcxproj`.

The `windows` and `linux` jobs each run their own system's companion after their tests under the `skip_build` guard. Linux uses `bash scripts/coverage-linux.sh --query-instrumentation-only --release-native`; the nightly `linux-coverage` job omits `--release-native` and runs after `gcovr` reporting, before its artifact upload. The runner performs a locked restore into the private `obj` tree, runs `--filter TestCategory=QueryInstrumentation` with `CollectCoverage=false` and `MFTLIB_EXPECT_QUERY_TESTS=1`, writes `query-instrumentation.trx` into the report directory (`MFTLib.Tests/coverage-report/` or `coverage-report/`), and requires `passed >= 23`, `failed == 0`, `notExecuted == 0` and `total == passed`. `scripts/release.ps1` runs the Windows companion step after `run-coverage.ps1` and before the WSL Linux native build and NuGet pack, and `tools/ci-preflight.sh` chains the companion onto the `windows`, `linux` and `linux-coverage` gates.

Three guards keep query test instrumentation out of shipped artifacts:

1. `RejectQueryTestInstrumentationPackOrPublish` in `Directory.Build.targets` (`BeforeTargets="_IntermediatePack;GenerateNuspec;Pack;PrepareForPublish;ComputeFilesToPublish;PublishOnly;Publish"`) fails any managed pack or publish when `QueryTestInstrumentation=true` or when `QUERY_TEST_INSTRUMENTATION` appears as an exact token in `DefineConstants`.
2. `scripts/QueryInstrumentationMetadata.cs` inspects raw PE/CLI metadata (`PEReader` and `MetadataReader`) of an `MFTLib.dll` byte array or stream without loading it, requiring assembly identity `MFTLib` and the seven expected index owner types and rejecting any of the three counter fields/properties/getters, the two counter helper `MethodDef`s, any `System.Action` field on `NamePool+ChainWalker`, `NameQueryMatches`, `PostingCandidates` or `ScanCheckpoint`, or any overload divergence from the eight observer-free shipping signatures of seven methods.
3. Both the shipping test suite (`QueryInstrumentationTests`, inspecting `MFTLib.UninstrumentedOutput`) and `scripts/Test-ReleasePackages.ps1` (inspecting the single `lib/net10.0/MFTLib.dll` ZIP entry) execute `QueryInstrumentationMetadata.AssertClean`, backed by negative controls over the real instrumented `MFTLib.dll` in the companion sentinel and in `scripts/test-release-package-validation.ps1`.

## Generated test summary

`test / report-guard` runs on every pull request and rejects any PR diff touching
`TEST-REPORT.md`, including additions and deletions. The report is generated on main
by CI, never edited in a PR or written by local coverage scripts.

The `test` workflow also runs nightly at 05:23 UTC. The report carries coverage, so
the `publish-report` job runs on `platform-agnostic-light` only in enabled nightly runs and
manual dispatches on main. It requires `linux-coverage` to succeed and accepts
`windows-coverage` succeeding or being skipped, not failing or being cancelled. The
report bot's push runs the pull request jobs like any main push and publishes nothing.
Nightly runs collect fresh results even when main has not changed.

The publisher downloads the current run's `linux-coverage` artifact and, when
Windows succeeded, `windows-coverage`. It uses the pinned
`ChristopherHX/gitea-download-artifact` action paired with the upload pin and runs
`tools/generate_test_report.py`, which verifies each downloaded `commit.txt`
against the source commit. When Windows was skipped, its section says it did not
run. The summary stays below
4096 UTF-8 bytes: per-project TRX Counters totals, passed, failed and skipped counts,
managed Cobertura line and branch coverage, optional native coverage (Linux lines, functions and branches; Windows lines),
source commit and workflow run id as plain text (no host links, so the tracked file passes the portability guard), and the run's creation timestamp. Skipped counts come from the per-result NotExecuted outcomes, because the producer leaves the Counters notExecuted attribute at zero. Full TRX
and coverage output remain CI artifacts. Identical inputs produce identical bytes.
The separate `pr-crew/coverage` status still reads only the Windows reports.

Publication uses `CI_REPORT_TOKEN`, the `test-report-bot` credential (the only bot allowed to
push to a default branch), for the checkout, the push and the workflow-run lookup, and commits
as `test-report-bot` (address `test-report-bot@<domain>`, the server host without its first label) with `chore: regenerate TEST-REPORT.md from <run id>`. An identical
file is not committed. An older rerun skips both comparison and publication when
the fetched main tip already holds a report from a newer run, ordered by run
creation time. A code-only advance does not prevent publication: the report is
committed on main's fetched tip and still names the measured commit. A concurrent
main update makes the ordinary non-force push fail safely.

Run the offline fixtures with `python3 -B tools/test_generate_test_report.py`.
To generate a local sample from unpacked artifacts, pass `--windows-artifact`
(or `--windows-skipped`), `--linux-artifact`, `--commit`, `--run-id`,
`--generated-at`, and an ignored `--output-path`. Do not generate the root report locally.

### Windows outage switch

While no Windows runner is available, the repository variable `WINDOWS_CI` set to `off`
skips the `windows` job in `test.yml` and the `quality-gate` job in `aislop.yml`, for pull
requests, merge-train pushes and main. The variable has no expiry. While it is `off`,
Windows tests, Windows coverage and the Windows aislop gate are not validated. The nightly
publisher still refreshes `TEST-REPORT.md` after a successful Linux coverage run and marks Windows skipped.
This is a temporary exception to the required checks above, not a change to them.

The repository owner suspends Windows CI by setting the repository Actions variable
`WINDOWS_CI` to `off` in the forge's repository Actions variables settings, and restores it by
deleting the variable. Do not restore it by setting some other value.

To confirm the restore, push to `main` after deleting the variable. The push must be eligible:
not a push that only changes `TEST-REPORT.md` (`aislop.yml` ignores it). On that fresh `main`
push, check that `test / Test (Windows)` and `aislop / quality-gate` execute their steps rather than
showing as skipped. The next nightly (or a manual dispatch on main) confirms `windows-coverage`
and report publication: `publish-report` either commits a fresh `TEST-REPORT.md` or logs
`Report is unchanged.`

The nightly run is not a receipt for both Windows checks. Only `test.yml` has a `schedule`;
`aislop.yml` runs on `pull_request`, `push` and `workflow_dispatch`, with no schedule. The
nightly confirms the Windows tests and report publication only, never the aislop gate.

### Linux outage switch

The repository variable `LINUX_CI` set to `off` skips the `linux` and `linux-package` jobs on every event.
Any other value, or none, leaves them on. While it is `off`, the Linux-specific tests, the
Linux-only script checks and the Linux package are not validated; the `core` job still runs on any
available runner. It is set, restored and confirmed as `WINDOWS_CI` is, checking `test / Test (Linux)`
and `test / linux-package`.

The switch does not cover a complete Linux outage. `added-lines` and the nightly `linux-coverage` job still need
a Linux runner and ignore it. `publish-report` can run on any light runner, but the nightly figures and
`TEST-REPORT.md` still require a successful `linux-coverage` job. `nightly-alert` runs on a light runner and can
report a failed or cancelled Linux coverage job.

### Nightly macOS tests

`.gitea/workflows/macos-tests.yml` holds the test job `Test (macOS)` on `macos-latest`, which runs
`scripts/run-tests-macos.sh` (every test but `DumpFile`) and then `scripts/run-tests-macos.sh --dump-file`. It measures no
coverage. It runs on a nightly schedule and on manual dispatch only: a `pull_request` or `push` trigger would post a
status that branch protection requires, so an offline macOS runner or a red macOS run would block every pull request
(`tools/check_workflow.py` pins the triggers). The test job is opt-in: it runs only while the repository variable `MACOS_CI`
is `on`, and is otherwise skipped, needing no runner. `NIGHTLY_CI` set to `off` also skips its scheduled runs.

The workflow's second job, `macos-alert` on `platform-agnostic-light`, runs after every scheduled run on main while `MACOS_CI` is
`on` and `NIGHTLY_CI` is not `off`. When `Test (macOS)` failed or was cancelled, `tools/nightly_alert_issue.py macos`
files the issue "Nightly macOS test run failed" with the run link and the existing `queue:wait` label to keep it out
of crew planning, or comments on it when it is already open. If the label lookup fails, the notifier reports the
error and creates no issue. A passing run comments on the open issue and closes it. The notifier uses `CI_REPORT_TOKEN`.

### Nightly switch

The repository variable `NIGHTLY_CI` set to `off` skips every job of a scheduled run of `test.yml` and
`benchmark-report.yml`. Unset, or any other value, does not suppress an otherwise eligible scheduled
job: `WINDOWS_CI` and `LINUX_CI` set to `off` still skip their jobs. Pushes and pull requests are unaffected.
While it is `off` no scheduled nightly coverage is measured on `main` (ordinary `main` pushes run without coverage instrumentation and post no status).

### Timing reporter pin

The repository variable `TIMING_REPORT_SHA` is the 40-character commit of `ci/timing_report.py` in the
`schoen-lab` repository that the main-push timing steps of `test.yml` fetch. When it is unset or is not a
full lowercase commit id, the fetch step fails. Among the timing steps only that fetch step is `continue-on-error`, so the
failure is nonfatal and the dependent timing steps are skipped; once the fetch succeeds, an error in a later
stamp, report or upload step can fail the core job.

## Benchmark report refresh

`.gitea/workflows/benchmark-report.yml` refreshes the one committed release report under `Benchmark/baselines/`
(the [owner ruling](api-decisions.md#release-benchmark-baselines-are-committed-reports)). It is separate from
`test.yml`, runs nightly at 05:17 UTC and on manual dispatch, and has no push trigger, so its own commit can never
start another refresh. `runs-on: benchmark-quiet-host` selects the owner's quiet benchmark workstation: the runner
there must advertise that label, and no other runner may. The job runs only on main and is skipped while the
`WINDOWS_CI` variable is `off`.

Steps (the build is a separate workflow step; the rest run through `scripts/benchmark-report-refresh.ps1` and the scripts it loads):

1. **Decide.** The run is skipped when the committed report's short sha already prefixes main's head, or when every
   commit after that revision is by `test-report-bot` (TEST-REPORT and report commits). A revision missing from the
   history runs. Manual dispatch with `force` true runs regardless.
2. **Build** Release x64 with `scripts/build-windows.ps1`.
3. **Quiet gate** (`scripts/benchmark-quiet-gate.ps1`). Before the wait starts, the refresh requests the first page of
   open issues to check read access. If that request fails, the run stops and reports the error.
   The gate samples every 5 seconds and requires a full trailing
   60 second window (`Ceiling(QuietSeconds / SampleIntervalSeconds)` samples, 12 at the defaults) whose unrounded
   arithmetic mean is at or under 15 percent total CPU and at or under 10 percent busy on the volume that holds the
   temporary folder the walk benchmark writes to (a disk-activity check precedes every quiet-box measurement).
   Individual samples over a limit do not restart the window; after 30 minutes without a qualifying full window the gate
   gives up. Both quiet and timeout summaries report the trailing window means (or that the window was incomplete)
   alongside the individual over-limit sample count, overall peaks and last sample readings. All five values are script
   parameters; the dispatch input `cpu_percent_limit` overrides the CPU limit (an impossible value exercises the busy
   path). The counters are `\Processor Information(_Total)\% Processor Utility`, which is what Task Manager shows
   because it accounts for frequency scaling and boost (`% Processor Time` counts busy time at any frequency), and
   `\LogicalDisk(<drive>)\% Idle Time` of the temporary folder's drive, whose busy percentage is 100 minus idle. Run
   `pwsh -NoProfile -File scripts/benchmark-quiet-gate.ps1` to read the gate on a host; it exits 0 when quiet and 3
   when busy. The gate does not pause the runner's own process, services or other runners.
4. **Busy box.** The run files the issue titled exactly `Benchmark needed when the box is quiet`
   (`scripts/benchmark-report-issue.ps1`; Mechanism, Evidence with the observed peaks and the run link, Detection,
   Done when) with the existing `queue:wait` label to keep it out of crew planning, or comments on the open one
   with that exact title. If the label lookup fails, the run reports the error and creates no issue. Otherwise
   this path ends successfully with no commit.
5. **Capture** (`scripts/benchmark-report-capture.ps1`). It runs the three commands of the
   [release benchmark checklist](handoff-release-0.3.0.md#benchmark-release-checklist) in that order, combines their
   reports, runs `Benchmark.exe compare` of the candidate against the committed report for the eight recipe
   scenarios, writes `Benchmark/baselines/<yyyy-MM-dd>-<short sha>.txt` and removes the previous report so exactly one
   remains. The report file holds only what the Benchmark runner writes; the gate observation goes in the commit
   message.
6. **Publish**, following `publish-report`: the push is by `test-report-bot` with `CI_REPORT_TOKEN`, nothing is
   committed when the files are unchanged or when main advanced since the checkout (the next nightly measures the new
   head), and the commit is `chore: refresh the release benchmark report from <short sha>` with the report name, the
   quiet gate observation, the temporary volume and the compare outcome in the body. A compare that exceeds a limit is
   recorded in the message and does not block publication; timing is evidence, never a gate. A published report
   comments on and closes the open "benchmark needed" issue.

The bot's push runs the whole `test` workflow (its `publish-report` job skips the bot) and is ignored by `aislop.yml`
through `paths-ignore: Benchmark/baselines/**`. `sync-consumers.yml` runs hourly rather than on pushes, and the folder
is not a consumer input, so a report commit alone does not cause a scheduled pin bump. `report-guard` does not cover the folder:
the release recipe and performance work commit reports by hand.

Offline tests: `pwsh -NoProfile -File scripts/benchmark-report.tests.ps1` (quiet gate with injected samples and
clock, capture naming and the single-file invariant, the skip decision, the issue dedupe and close, the orchestration
order) and `bash scripts/benchmark-report-workflow.tests.sh` (trigger shape, runner label, token and server
environment, ignore lists, with negative controls). The Windows job runs the first and the Linux job the second.
The counters, the runner label, publication and the issue calls need the benchmark host and the forge; their first
run is the check.

## Local CI preflight

Run from Git Bash on Windows or Bash on Linux:

```bash
bash tools/ci-preflight.sh --changed-from gitea/main
bash tools/ci-preflight.sh --all
bash tools/ci-preflight.sh --only coverage-status
```

Scopes: `docs`, `scripts`, `preflight-tests`, `build-script`, `coverage-status`, `generate-test-report`, `release-offline`, `core`, `windows`,
`linux`, `linux-package`, `sync`, `aislop`, and `init`. Repeat `--only` to select several.
Unknown arguments, unknown scopes, missing values and mixed modes exit 2.
Every selected gate runs in the foreground, even after another gate fails.
Any gate failure exits 1; successful host-reproducible gates exit 0. `SKIP`
never means that the unavailable gate passed. The final verdict explicitly
covers only the selected host gates, not the complete remote CI verdict.

`--changed-from` keeps its local input adapter,
`preflight_changed_paths` in `tools/ci-preflight.sh`: it compares the supplied
ref directly with the working tree (CI's adapter, `scripts/ci-changed-files.sh`, instead diffs `FETCH_HEAD...HEAD`, the merge-base comparison), including staged and unstaged
changes, then enumerates untracked, unignored files. It makes no fetch;
refresh a stale local reference before running. Only after both Git commands
succeed does `preflight_main` source `scripts/changed-files.sh` and pass their
combined output to `changed_files_skip_build` and `changed_files_path_scopes`. The shared rule
above decides whether build, coverage, and package gates may be skipped, and
the [path scopes](#path-scopes) skip each tooling self-test gate
(`preflight-tests`, `post-clean-tests`, `core-tools`, `build-script`, `aislop-tests`, `coverage-child`,
`coverage-status`, `generate-test-report`, `release-offline`,
`init-linux`, `init-pester`, `sync`, `linux-package-tests`, `nightly-alert`, `added-lines`, `verified-tree`, and the package build, check and smoke gates by the `linux-package-build` scope) whose inputs did not change,
reported as `SKIP <gate>: changed paths exercise none of its inputs`. Empty
input, inspection failure (including a failed untracked-file enumeration with
partial output), and failure to load or run the classifier run all selected gates. `--all` and
`--only` do not load the classifier. Docs, script syntax gates, and aislop remain
unfiltered, subject to their existing host availability.

| Scope/gate | Windows | Linux | Shared CI implementation |
| --- | --- | --- | --- |
| `docs` | Run | Run | `scripts/test-agent-instructions.sh`: restore, managed build, AgentInstructionsTests (budgets, links, server context, maintained tools and portability) |
| `scripts` / `script-syntax`, `script-syntax-tests` | Run | Skip | `scripts/test-script-syntax.ps1` and `scripts/script-syntax.tests.ps1`, unfiltered syntax gate and offline regressions |
| `preflight-tests` | Run | Run | `scripts/ci-preflight.tests.sh`: dispatcher, shared classifier, CI adapter, and workflow delegation; run by the core CI job |
| `preflight-tests` / `post-clean-tests` | Run | Skip | `scripts/ci-post-clean-destructive.tests.sh`, the post-clean verification against a throwaway repository |
| `build-script` / `build-script` | Run | Skip | `scripts/build-windows.tests.ps1` |
| `build-script` / `aislop-tests` | Run | Skip | `scripts/ci-aislop.tests.ps1`, independent scanner regression gate |
| `build-script` / `coverage-child` | Run | Skip | `scripts/test-native-coverage-elevated.ps1`, shared child protocol and both coverage callers |
| `release-offline` | Run (pwsh) | Run (requires pwsh) | `scripts/test-release-offline.sh`, offline package-validation and release-note regressions |
| `coverage-status` | Run (pwsh) | Run (requires pwsh) | `scripts/test-coverage-status.ps1`, offline publisher regression tests |
| `generate-test-report` | Run (Python 3.11+) | Run (Python 3.11+) | `tools/test_generate_test_report.py`, `tools/test_coverage_decrease.py`, `tools/test_coverage_floor.py`, offline summary-generator, decrease and floor regressions |
| `init` / `init-linux` | Skip | Run | `scripts/init.tests.sh`, `init.sh` against command doubles; also selected by the `linux` scope |
| `init` / `init-pester` | Run | Skip | `scripts/test-init-pester.ps1`, in-process Pester 6 tests of `init.ps1` branch logic; selected by the `init-pester` path scope |
| `core` / `core-tools` | Run | Run | `scripts/run-tests-core.tests.sh`, `tools/test_trx_outcomes.py`, `tools/test_post_advisory_coverage.py`, offline checks of the core entry point, the skipped-test check and the advisory status |
| `core` | Run | Run | `scripts/run-tests-core.sh --coverage` (native and managed build, the core selection with managed coverage), then `tools/trx_outcomes.py skipped`; it posts no status |
| `windows` | Run | Skip | `scripts/run-tests.ps1 -Selection OsSpecific -NoCoverage` (native and managed build, the Windows-specific tests) plus `scripts/test-query-instrumentation.ps1`, followed by `scripts/smoke-package-windows.ps1` |
| `linux` | Skip | Run | `scripts/run-tests-linux.sh --selection os-specific` (Release native build, the Linux-specific tests) plus `scripts/coverage-linux.sh --query-instrumentation-only --release-native` |
| `nightly-alert` | Run | Run | `tools/test_nightly_alert_issue.py`, offline nightly alert issue decisions |
| `added-lines` | Run | Run | `scripts/added-lines-report.tests.sh`, offline added-lines report decisions with a fake tool, plus one real-`diff-cover` integration check (a temporary git repository, asserting the Markdown line `- Benchmark/Program&#46;cs (N%): Missing lines 8`) that runs only when `diff-cover` is on PATH: runs in CI when the `added-lines` step is selected and the core job is on the Linux image (runner-pinned 12.0.0), optional locally with `diff-cover` on PATH, skipped silently without it |
| `verified-tree` | Run (Python 3) | Run (Python 3) | `tools/test_verified_tree.py`, offline lookup of a merge-train run for the main push's exact tree |
| `windows-coverage` (only with `--only`) | Run | Skip | `scripts/run-coverage.ps1 -NonInteractive`, the nightly Windows coverage run |
| `linux-coverage` (only with `--only`) | Skip | Run | `scripts/coverage-linux.sh` (native and managed coverage) plus `scripts/coverage-linux.sh --query-instrumentation-only` |
| `linux-package` | Skip | Run | `check-linux-native.tests.sh`, `build-linux.sh` (builds, then runs the managed `TestCategory=Smoke` tier), `check-linux-native.sh`, `smoke-package-linux.sh` under `scripts/` |
| `sync` | Run | Run | `scripts/sync_consumers.tests.sh`, offline transport fixtures covering the bump, dormant and mismatch outcomes of the expected-consumers list and the dry run that ends an idle hourly tick |
| `aislop` | Run | Skip | Windows build plus `scripts/ci-aislop.ps1`, shared with the quality workflow |

The `generate-test-report` scope runs the same offline regression as the core CI job.
Select it with `bash tools/ci-preflight.sh --only generate-test-report`;
`--all` includes it, and `--changed-from` skips it for docs-only/pin-only changes
and for changes that touch none of its path-scope inputs.
It requires Python 3.11 or newer but no publication credentials. Fixture output stays in a
temporary directory; the root `TEST-REPORT.md` is not generated. A failing
regression fails preflight while the remaining selected gates still run.

Install the same prerequisites as the selected CI jobs beforehand: .NET 10,
Windows MSVC/amd64 MSBuild, reportgenerator, pwsh, Git/Bash, and the C# scanner
tools; the preflight tests need Python with PyYAML. Linux coverage/package scopes need CMake, Ninja, g++, gcovr and Python.
The aislop scope also requires Node and the built pinned fork checkout, with no
global aislop launcher required.
Missing tools on a supported platform fail their gate rather than silently skip.
NuGet restore may need a populated offline cache. Preflight does not install tools.

Local preflight and the Windows quality workflow both execute
`scripts/ci-aislop.ps1`. It consumes an already-built fork checkout at
`AISLOP_HOME`, defaulting locally to `~/aislop`. It validates the lowercase
40-character pin in `.aislop/fork-commit`, the checkout's exact HEAD, clean
tracked source, and the presence of `dist/cli.js`. It runs that CLI's
`--version` command and prints its version, checkout commit, and required pin
before executing `ci . --json`. Provision and build the pinned checkout
before running locally; the shared gate does not acquire or install tools.

The default report is `.aislop/preflight/report.json` under the repository.
Use `-ReportPath` for another destination; relative paths are repository-relative.
Scanner stdout is preserved there even when JSON validation or the gate fails.
Empty, malformed, or null JSON and fewer than ten scanned files fail the gate.
A nonzero scanner exit remains a failure. When it leaves the score at or above `failBelow`, the gate prints the report's missing tools, engine failures and failed engines in one `aislop gate: exited nonzero` line, also appended to the evidence log. While waiting, the gate observes the
process every five seconds and emits a heartbeat every sixty seconds so a
quiet scan does not lose its CI log lease. It waits for redirected output to
finish before reading the report. On scanner failure it groups score-affecting
findings, reports the omitted report-only count, and explicitly says when no
score-affecting findings were reported. Full diagnostics remain in the JSON.

Run the gate regression checks with
`pwsh -NoProfile -File scripts/ci-aislop.tests.ps1` and the preflight caller
checks with `bash scripts/ci-preflight.tests.sh`. The gate tests include real
Git/Node fixtures and deterministic heartbeat observations. The preflight
caller checks run their cases in one shell and capture output through files
in a scratch directory under the ignored `artifacts/`, deleted at exit, because
a fork costs tens of milliseconds on Windows. Only harness setup and cleanup,
the dispatcher's own subshells, cases that would leak shell state, and the
deliberate real launches (the classifier and detector command lines, the real
Git merge-base fixture and the Windows post-clean PowerShell fixture) start
processes.

The runtime also lists checks that cannot be reproduced offline on either host:
coverage status publication (Gitea token and historical main-line statuses),
consumer pin publication (workflow writing other repositories), and
Actions provisioning, cache transfers and artifact uploads. Windows post-clean
init verification is main-push-only and destructively cleans its CI checkout;
local PR preflight reports it skipped. `RequiresAdmin` tests remain excluded
by the same noninteractive coverage script CI uses. Linux-only gates require
a Linux run; Windows coverage and aislop require a Windows run.

The Linux initialization check is separate from the preflight `linux`
scope, which runs coverage. Reproduce it on Linux from a checkout without
build artifacts using:

```bash
set -euo pipefail
test ! -e MFTLib.Tests/bin/x64/Release/net10.0/MFTLib.Tests.dll
./init.sh --build
test -f MFTLib.Tests/bin/x64/Release/net10.0/MFTLib.Tests.dll
dotnet test MFTLib.Tests/MFTLib.Tests.csproj -c Release -p:Platform=x64 --no-build --filter 'FullyQualifiedName~AgentInstructionsTests'
```

The command is not a pr-crew preflight-protocol opt-in, and the crew does not invoke it.

## Quality gate: aislop

This project uses **aislop** as a deterministic quality gate for AI-written code
(narrative comments, swallowed exceptions, `as any`, dead stubs, oversized
functions, etc.) across TS/JS, Python, Go, Rust, Ruby, PHP, Java, and C#.

Local development uses an installed C#-capable `aislop`, pinned to a **specific commit** of
the fork `mtschoen/aislop` (which adds the C# engine: roslynator + jb
inspectcode; upstream npm `aislop` is Python-only). Note that the local global
installation pin and the CI commit pin (`.aislop/fork-commit`) are separate
things to keep in rough sync. Call the installed binary directly - do NOT use
`npx aislop`, which pulls upstream from npm with no C# support:

- **Before declaring work complete**, run `aislop scan .` and address findings.
- **Before committing**, run `aislop scan --staged` (staged files only).
- `aislop fix` auto-clears mechanical issues (formatting, unused imports, dead
  code); `aislop fix --claude` hands the rest back with full context.
- `aislop ci .` is the gate - exits non-zero if the score drops below the
  threshold (`failBelow: 100`) in `.aislop/config.yml`. Treat a failing gate
  like a failing test.

### aislop gate skipped lint passes

`aislop.yml` supports two pull-request skip tiers through `scripts/ci-aislop.ps1`:

- **Pull-request InspectCode tier (owner ruling, issue 1439):** Every `pull_request` run sets `SKIP_INSPECT_CODE` and
  passes `-SkipInspectCode` to `scripts/ci-aislop.ps1`, which adds `--skip-engine lint.csharp.jb,lint.cpp.jb` to
  `aislop ci`. The scanner lists both names under top-level `skippedByRequest` in its JSON report while keeping
  `lint.csharp.roslynator` and all other engines active, and the gate prints
  `aislop engines skipped by tier: lint.csharp.jb, lint.cpp.jb`.
- **Docs-only and pin-only pull requests (owner ruling, issue 1278):** `aislop.yml` runs `scripts/ci-changed-files.sh`,
  the same classifier as `test.yml`, and passes `-SkipSlowLintEngines` when the event is a pull request and
  `skip_build` is `true`: every changed path is a docs path, or the only change is `.aislop/fork-commit`. "Pin-only"
  is read narrowly, as exactly that one path; a pin change together with any other path is mixed and keeps the
  pull-request InspectCode tier. `-SkipSlowLintEngines` takes precedence over `-SkipInspectCode`, adding
  `--skip-engine lint.csharp.jb,lint.cpp.jb,lint.csharp.roslynator` once with no duplicates; the scanner lists all
  three names under top-level `skippedByRequest` (with `skipped-by-request` status on the two C# lint execution
  records; there is no separate C++ JetBrains execution record), and the gate prints
  `aislop engines skipped by request: lint.csharp.jb, lint.cpp.jb, lint.csharp.roslynator`. The other engines still run
  and can fail the gate. Classification is path-based rather than by file type (for example, a path under `docs/`
  classifies as docs regardless of extension), and a failed or unavailable changed-file inspection clears
  `skip_build`.

Pushes to `main`, `pr-crew/merge-train/**` pushes, manual `workflow_dispatch` runs, and local `scripts/ci-aislop.ps1` /
`tools/ci-preflight.sh --only aislop` runs set neither switch and keep the full engine set, InspectCode included.
`scripts/ci-aislop.tests.ps1` covers the default run, both switches, combined precedence, scanner arguments and
workflow wiring; `scripts/ci-preflight.tests.sh` covers the classification.

### Local scans versus the pinned Windows gate

A local `aislop scan .` or `aislop scan --staged` is advisory. It runs whichever fork revision is installed (check `git -C "${AISLOP_HOME:-$HOME/aislop}" rev-parse HEAD` against `.aislop/fork-commit`; `aislop --version` is only supplementary metadata because different commits can share a version string), which can differ from the CI pin, and it runs on the local platform. Only the Windows `aislop / quality-gate` job, or its local equivalent `scripts/ci-aislop.ps1` on Windows (see [local CI preflight](#local-ci-preflight)), is the gate: it checks the pinned fork commit and the full engine set (except on pull requests, which skip JetBrains InspectCode by tier and also skip Roslynator when docs-only or pin-only as described above).

On Linux the scan is partial. JetBrains InspectCode cannot load `MFTLibNative.vcxproj` without the Visual Studio C++ targets and reports `MSB4278`, Roslynator solution analysis can fail on the installed SDK, and the scan then falls back to per-project analysis that can report warnings on lines the change never touched (AsyncFixer01 in `Benchmark/BenchmarkRunner.MftEnumeration.cs` and `MFTLib/Index/FileIndex.Watch.cs`, IDISP001 in test and in-memory store sources). When a Linux scan reports an engine failure, treat its findings as unverified, record the scanner revision and platform next to the result, and run the full check on Windows. To tell whether a Linux finding is new rather than pre-existing, compare it against the base branch under the same scanner revision and platform or reproduce it independently; a Linux scan is never evidence that the pinned Windows gate passes or fails. Do not suppress rules or edit `.aislop/config.yml` to quiet a partial scan.

### Independent InspectCode release verification

Before MFTLib 0.3.0 and subsequent releases ship, the whole solution must be verified clean at WARNING severity and above across all projects using JetBrains InspectCode directly:

```powershell
.\scripts\build-windows.ps1
jb inspectcode MFTLib.sln --severity=WARNING --no-updates --no-build '--properties=Configuration=Release;Platform=x64' --output=artifacts/inspectcode-report.sarif
```

- **Pre-build with `build-windows.ps1`**: `MFTLib.sln` contains the native C++ project `MFTLibNative.vcxproj` alongside managed projects. A bare `dotnet build` cannot compile `.vcxproj`, while InspectCode's internal build attempts to invoke MSBuild without the trailing-backslash `SolutionDir` and platform conventions needed by mixed solutions on Windows. Always pre-build with `scripts/build-windows.ps1` and pass `--no-build`.
- **Properties parameter**: In PowerShell, single-quote the `--properties` argument (`'--properties=Configuration=Release;Platform=x64'`) so semicolons are not parsed as command separators.
- **Severity threshold**: `--severity=WARNING` reports all WARNING and ERROR findings across both managed C# and native C++ code. The release floor is 0 findings across the solution.
- **Suppressions**: Any retained suppression directive must use the tool-specific mechanism (`// ReSharper disable once <rule>` or `// ReSharper disable <rule>`) accompanied by a clear, written reason (`-- <reason>`).

### CI gate (Windows)

`.gitea/workflows/aislop.yml` runs the gate on every PR and on push to `main` or to a `pr-crew/merge-train/**` branch.
It runs on **windows-latest**, not Linux like the rest of the fleet: `MFTLib.sln`
includes the native `MFTLibNative.vcxproj`, which only loads/builds under
MSBuild + MSVC, and both jb inspectcode and roslynator load the full solution.
`lint.csharp.jbProjects` in `.aislop/config.yml` scopes the C# jb inspection to the six
C# projects, and `lint.cpp.jbProjects` scopes the native ReSharper C++ inspection to
`MFTLibNative`, which the same gate also scores with clang-tidy, cppcheck and clang-format.
The pinned fork runs Ruff on the Python files under `tools/`, including tests, as part of
its lint engine. The Windows gate requires Ruff and fails if the scanner cannot find it
(`ci.failOnMissingTools`).

`lint.jbTimeout` in `.aislop/config.yml` (aislop key, positive integer milliseconds, default 600000) is the
time limit of the shared C#/C++ jb inspectcode pass for `MFTLib.sln`. It is 1200000 (20 minutes) because CI
exceeded the 10-minute default (`Command timed out after 600000ms: jb`) at score 100 with no finding.
Runner contention is a suspected cause, not a measured diagnosis. The workflow's `timeout-minutes: 60`
allows one 20-minute pass plus 40 minutes for checkout, the native build, the scanner build and other work; on the
slowest Windows runner those steps alone have used about 1000 seconds before the scan began. The key needs the fork commit pinned
in `.aislop/fork-commit` to include it.

`lint.csharp.projectEvaluation` is true because jb and roslynator evaluate MSBuild projects, and aislop's trust gate
silently skips them without the opt-in (required since aislop 0.14.1); the repository is first-party code, so
evaluation is trusted. At the `lint.cpp.jbSeverityFloor` of `SUGGESTION`, the gate reports ReSharper C++ suggestions,
warnings and errors, but not hints. The native tree is scored by cppcheck, clang-tidy, clang-format, ai-slop and jb inspectcode.

`MFTLib.sln.DotSettings` raises `CppParameterNamesMismatch`,
`FieldCanBeMadeReadOnly.Global`, `MemberCanBePrivate.Global`,
`MemberCanBePrivate.Local`, and `UseAwaitUsing` to warning. These checks run
when the InspectCode tier is enabled.

`security.audit` is true so the security engine audits the seven solution `.csproj` files using the `obj/project.assets.json`
files produced by `scripts/build-windows.ps1` (making at most one advisory index lookup to `api.nuget.org` per cold run,
per the 2026-12-14 owner ruling). `exclude` in `.aislop/config.yml` excludes `scripts/package-smoke/**` because
`PackageSmoke.csproj` is outside `MFTLib.sln` and is restored only with `-p:MFTLibPackageVersion` by the package-smoke
scripts. `engines.architecture` is true and enforces the boundary rules in tracked `.aislop/rules.yml` (un-ignored in
`.gitignore`), complementing `NamespaceBoundaryTests`'s IL checks with P/Invoke placement and `.csproj` reference rules.

The workflow prepares the `schoen/aislop` fork at the commit in
`.aislop/fork-commit` on every run: it clones it from the forge into the job-private, gitignored
workspace directory `.aislop-fork` and installs with pnpm. The directory is gitignored, which aislop honors, so
the scan never reads the fork's source. No cache is used: measured over 433 retained gate runs the cold
clone and install took a median of 14 seconds, less than the 23 seconds the cache restore, link repair and
evidence steps cost on a hit (issue 1368).
After preparation it resolves that checkout into `AISLOP_HOME` and
invokes `scripts/ci-aislop.ps1 -ReportPath` with
`$env:RUNNER_TEMP/aislop-report.json`. The shared script owns scanner execution,
heartbeats, report validation, diagnostic display, and the gate result.
Workflow preparation and host provisioning remain separate responsibilities.
It deliberately does NOT use `actions/setup-node`
(its 7zr extraction dies with exit code 2 on the host-mode act_runner). The
build step calls `scripts/build-windows.ps1`, the same Windows recipe used by coverage and `init.ps1 -Build`. The shared script requires amd64 MSBuild; a 32-bit binary cannot resolve legacy SYSTEM-profile checkout paths. `aislop / quality-gate
(pull_request)` is covered by the wildcard status context `*` in the branch protection
rule on `main`, as is every other check reported on the pull request (including `test / docs`),
which must resolve as success or Skipped before merge, so a failing gate blocks the merge.

The global pin is a commit-ish, not a version. Do not assume a tag: the `v0.14.1`
tag and the commit currently installed both report version `0.14.1` but are
different commits, so installing the tag would change the code that runs. Ask the
binary what it is rather than trusting this file:

```powershell
aislop --version
pnpm ls -g --depth 0            # or read the spec in pnpm's global package.json
```

To move the global binary to a different commit or tag of the fork:
`pnpm add -g --allow-build=aislop "github:mtschoen/aislop#<commit-ish>"`
(CI pin updates are separate and tracked in `.aislop/fork-commit`.)

## Performance claims in pull requests

A pull request that claims or risks a performance change in MFT enumeration, record parsing, name matching, or index
writes or queries pastes `Benchmark.exe compare` output for each affected scenario into its body. Compare against the
reference, the one committed report in `Benchmark/baselines/` (a scenario it
lacks has no reference yet: say so), measured on a quiet machine (no other builds,
tests or agent lanes running) with the same inputs and iteration count as that report. Scenarios by area:
`mft-enumeration-*` for enumeration, parsing and name matching (from `Benchmark.exe mft-enumeration`);
`exact-search` and `substring-search` for index queries (from `Benchmark.exe index`); and
`directory-walk-sequential` and `directory-walk-parallel` for the directory walk. Paste the comparison lines and the
reproduction command, not the raw report. A machine that cannot be made quiet makes the comparison unavailable: say so
in the body instead of pasting noisy numbers. Timing is evidence for review, never a CI gate. See the
[benchmark contract](benchmark.md) and the [release benchmark checklist](handoff-release-0.3.0.md#benchmark-release-checklist).

## Public surface test

`MFTLib.Tests/PublicSurfaceTests.cs` compares the public surface with the approved files in `MFTLib.Tests/PublicSurface/` and runs in the core job; see `docs/architecture.md`.

## Agent instruction budgets

### Tracked-content portability

`AgentInstructionsTests.TrackedFiles_ContainNoPrivateDeploymentReferences` enumerates
`git ls-files -z` and reads each tracked working-tree file, including hidden configuration.
It rejects user-directory literals, private deployment hosts and workstation names,
and private checkout pointers. Git failures, missing metadata and unreadable files fail
the gate. There are no file exemptions; the detector scans its own source and has
negative controls. Stage intended additions and removals before local verification.
The same class checks the scanner and consumer-sync server context.
`.plan` and `.maintenance.json` remain tracked; the latter preserves actioned and rejected maintenance findings.

### Character budgets

`MFTLib.Tests/AgentInstructionsTests.cs` checks that the root `AGENTS.md` stays
strictly below 15000 Unicode characters and that every blank-line-delimited
block stays strictly below 3000. `.gitattributes` pins `AGENTS.md` to LF, so the
limits are identical on every platform and `wc -m AGENTS.md` matches the test.
`AgentInstructionsTests.InstructionFile_HasNoCarriageReturn` fails a checkout
that contains any carriage return. The test project copies the source document to
`repository-docs/AGENTS.md` in its output on every build. Missing input fails.

Run `dotnet test MFTLib.Tests/MFTLib.Tests.csproj -c Release -p:Platform=x64 --filter FullyQualifiedName~AgentInstructionsTests`.
Run `wc -m AGENTS.md` in a UTF-8 locale for the independent whole-file count.
After editing the document, build before using `--no-build` so the tested copy
is current. The `docs` job, as well as the Windows and Linux coverage jobs, run these tests.
Keep operational rules in the root file; move narrative unchanged into its
linked reference pages instead of raising the limits.
