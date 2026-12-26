# MFTLib 0.3.0 release runbook

The [CHANGELOG](../CHANGELOG.md) describes the release contract: one `FileIndex`
for broker-backed live volumes, in-process local scans, saved MFT dumps and
directory walks, with a separate `MFTLib.TestExtensions` package and two samples.
Run these steps at `<release commit>`; pins and measurements belong in the maintainer's release checklist.

## Ordered release steps

1. Confirm Gitea `main` and GitHub `main` both contain `<release commit>`.
   Gitea is canonical; GitHub supplies the public SourceLink history.
2. Complete attended library and consumer smokes at that commit. Record the exact
   library and consumer pins, test counts, coverage and results in the maintainer's release checklist.
   Verify the required checks in [quality gates](quality-gates.md).
   - Run the [standalone volume accuracy check on drive E](volume-accuracy.md#running-it) and record
     `Result: PASS, no unexplained differences.` in the maintainer's release checklist.
   - Complete the [benchmark release checklist](#benchmark-release-checklist) on a quiet machine before the clean-tree release dry run. Record each scenario's comparison result and the measured code revision in the maintainer's release checklist.
3. Run the dry run on a Windows release host with the documented toolchains and WSL distribution.
   For both modes, set `MFTLIB_GITEA_REPOSITORY_URL` to the canonical repository's
   literal HTTPS or SSH URL. Missing input and remote aliases fail before the pipeline starts.

   ```powershell
   .\scripts\release.ps1 -DryRun
   ```

   The [release script](../scripts/release.ps1) requires a clean tree, no existing
   release tag, and the release commit on both mirrors. It cleans the solution,
   runs `scripts/run-coverage.ps1 -Configuration Release` (which restores and builds),
   then runs `scripts/test-query-instrumentation.ps1`. The coverage run
   self-elevates through a UAC prompt and runs the admin tests, so run the dry run and the
   publish run attended from a session that can approve elevation.
   It builds the Release linux-x64 library in WSL through `scripts/build-linux.sh`
   and validates it with `scripts/check-linux-native.sh`. The library path is supplied
   to packaging as `-p:MFTLibLinuxNativeLibrary=<path>`; both managed projects are
   packed and validated with `Assert-ReleasePackages` and `Assert-ReleaseSymbolPackages`,
   and the packed MFTLib package then goes through `scripts/smoke-package-windows.ps1 -PackagePath`.
   The dry run stops there; `-Publish` runs the same steps first.
4. Read the printed glibc and libstdc++ symbol versions. Edit README, CHANGELOG and
   [Linux package](linux-package.md) only if the measured floors differ from glibc
   2.33 and GLIBCXX_3.4.22. Repeat validation at the resulting release commit.
5. Run and verify both full (untiered) CI checks on the exact `<release commit>`
   before publishing so the release never rests on tiered runs alone:
   - **(a) Full InspectCode (`aislop` workflow):** Manually dispatch
     `.gitea/workflows/aislop.yml` (`workflow_dispatch`) on `<release commit>` and
     confirm it succeeds with `aislop score 100` and no skipped engines (only pull
     requests skip engines; see
     [aislop gate skipped lint passes](quality-gates.md#aislop-gate-skipped-lint-passes)).
     In the scanner JSON report, top-level `skippedByRequest` must be absent
     (neither `lint.csharp.jb`, `lint.cpp.jb`, nor `lint.csharp.roslynator` skipped)
     and the shared `jb inspectcode` execution covering both C# and C++ scopes
     (`MFTLib.sln`) must have status `ran` (there is no separate C++ JetBrains
     execution record). Because `.gitea/workflows/aislop.yml` currently does not
     upload `aislop-report.json` or print `engines.lint.executions` on passing runs,
     verify the dispatched job log has no skip flags or `aislop engines skipped`
     line and ends with `aislop score 100`, and inspect those JSON report fields
     directly by running `pwsh -NoProfile -File scripts/ci-aislop.ps1` on Windows
     (`.aislop/preflight/report.json`) alongside the
     [independent InspectCode release verification](quality-gates.md#independent-inspectcode-release-verification)
     check.
   - **(b) Full test run (no fast-tier filtering):** Manually dispatch
     (`workflow_dispatch`) -- or verify a completed nightly (`schedule`) run -- of
     `.gitea/workflows/test.yml` on `<release commit>` so `windows-coverage`
     (`scripts/run-coverage.ps1 -NonInteractive` plus `scripts/native-coverage.ps1`),
     `linux-coverage` (`scripts/coverage-linux.sh` plus
     `--query-instrumentation-only`), `docs`, and `linux-package` all pass with no
     `DumpFile` fast-tier filtering (see
     [nightly coverage and dump-file tests](quality-gates.md#nightly-coverage-and-dump-file-tests)).
     Step 3's dry run already covers the full Windows suite including `DumpFile`,
     elevated `RequiresAdmin`, and query-instrumentation tests, while its WSL build
     runs only the Linux `Smoke` tier; the dispatched or nightly `test` workflow
     supplies the full Linux run and the CI coverage artifacts checked under
     [Release measurement evidence](#release-measurement-evidence).
   - Record both workflow run links and results -- along with the attended
     `RequiresAdmin` result from step 3 and the local/independent InspectCode check
     result -- in the maintainer's release checklist before step 6 (publish).
6. **Owner only:** publish from the validated release commit:

   ```powershell
   .\scripts\release.ps1 -Publish
   ```

   Before starting, confirm that the NuGet API key file (`NUGET_KEY_FILE`, else `~/nugetkey`)
   exists and that `gh` is authenticated: the script checks the key file only after the full
   pipeline, and `gh` only at the last step.

   The script pushes MFTLib to NuGet first, then MFTLib.TestExtensions. It creates
   the release tag and pushes it to Gitea first, then GitHub. `gh release create`
   attaches both packages and symbol packages, using only the extracted `## 0.3.0`
   CHANGELOG section as its notes. A missing version heading fails before publishing;
   the temporary notes file is deleted after release creation.
7. **Owner only:** after the NuGet integrations of file-wizard and git-wizard are
   verified, remove file-wizard and git-wizard from `scripts/expected_consumers.txt` in
   a pull request. `schoen-lab` stays listed permanently: it keeps MFTLib as its
   `satellites/mftlib` submodule, which keeps MFTLib testable there, so the
   [consumer pin-bump workflow](#consumer-pin-bump-workflow) keeps bumping that pin and
   never goes dormant. Dispatch `sync-consumers` on `main` and confirm it succeeds and
   bumps or finds current the `schoen-lab` pin.

## Consumer pin-bump workflow

The workflow, `scripts/sync_consumers.sh`, `scripts/sync_consumers.tests.sh`,
`scripts/consumer_inputs.sh`, `scripts/mftlib_submodules.sh`, `scripts/expected_consumers.sh`,
`scripts/auto_bump_pull_request.sh`, their `docs/maintained-developer-tools.md` rows,
the `sync` scope and the `Test the consumer sync script` step stay in the tree whether
or not a consumer pins MFTLib by submodule. `scripts/expected_consumers.txt` names the
repositories expected to pin it: the workflow bumps exactly those, stays dormant
while the list is empty and nothing pins MFTLib, and fails on any difference between
the list and what it finds.

To add a consumer, add its repository name to `scripts/expected_consumers.txt` in
the change that adds that consumer's MFTLib submodule. A consumer that gains a
submodule without being listed turns the next `main` push red with
`<owner>/<name> pins MFTLib with a submodule gitlink but is not listed in
scripts/expected_consumers.txt; add <name> to that file`. Follow the
[source-build recipe](#source-build-recipe-while-a-consumer-pins-mftlib-by-submodule)
below.

The TEST-REPORT publisher in `.gitea/workflows/test.yml` uses `CI_REPORT_TOKEN`; only
`.gitea/workflows/sync-consumers.yml` reads the `MFTLIB_SYNC_TOKEN` Actions secret.

Keep the scanner fork's separately named consumer-sync workflow untouched.
Preserve MFTLib's `.gitea/workflows/aislop.yml` and its scanner assertions.

### Source-build recipe while a consumer pins MFTLib by submodule

A consumer that builds MFTLib from a git submodule follows this recipe; with no such
consumer the pin-bump workflow is dormant and nothing here applies:

1. Declare a submodule URL resolving to the canonical MFTLib repository on the consumer's forge.
   file-wizard and git-wizard use `external/MFTLib` with the relative URL `../MFTLib.git`, keeping
   the same Gitea instance and owner. The gitlink is the only stored MFTLib revision.
2. Pin bumps are automatic: a bump pull request that does not compile is expected, and
   its CI and the review crew fix it. `sync-consumers.yml` runs hourly (cron `41 * * * *`,
   UTC, from `main` only; skipped while the repository variable `NIGHTLY_CI` is `off`)
   and by `workflow_dispatch` for an immediate bump. The cron is the batching: each run
   reads origin's exact `refs/heads/main` tip after it is admitted, so every merge
   between two ticks lands in one bump. Only exact `refs/heads/main`, checked
   case-sensitively, is eligible. The single job holds the serialized
   `sync-consumers-fan-out-${{ github.ref }}` group (`cancel-in-progress: false`), so an
   overlapping tick or dispatch waits and then reads the tip and the pins afresh. Each
   run first calls `scripts/sync_consumers.sh --dry-run`, which reads and compares but
   writes nothing. With no planned writes, the run ends before the sync tests
   and still fails if a lookup failed. With planned writes, even if a peer lookup
   failed, the tests run and the writer runs
   `scripts/sync_consumers.sh`, which enumerates `schoen/*` repositories and
   opens `chore/mftlib-pin-bump` pull requests as `claude-code`, using the
   `MFTLIB_SYNC_TOKEN` Actions secret. It compares the selected SHA against matching
   gitlinks on the default branch and any open bump branch before writing, so a queued
   older selection cannot undo a newer main pin. The writer reports any remaining
   failures after attempting the healthy consumers. An already-current default branch
   needs no action. Scheduled ticks also leave an open bump alone when its pin
   already covers the selected tip's consumer inputs. Manual dispatch can recover
   failed PR publication: it refreshes an open bump and re-requests auto-merge
   without pushing again at the same pin, or advances it after a docs-only change.
   Append bumps still retain their title and body. A run with bumps to check reads
   canonical MFTLib `main` history once into its temporary directory. `.gitmodules`
   supplies the submodule path. Repositories without an MFTLib submodule are not consumers.
3. The run compares the consumers it finds with `scripts/expected_consumers.txt` before
   it bumps anything. Exactly the listed consumers, at least one: each is bumped, and a
   failed bump exits nonzero. An empty list with none found: the run prints the dormant
   line and exits zero. Any difference (a listed repository without an MFTLib submodule,
   a listed name that was never examined, a found consumer that is not listed) exits
   nonzero with nothing cloned or pushed. The workflow supplies `GITEA_URL`
   from its server context; direct script invocations must provide `GITEA_URL` and
   `GITEA_TOKEN`, while optional `GITEA_OWNER`, `SELF_REPO` and `EXPECTED_CONSUMERS_FILE`
   retain their documented defaults.
4. Populate source with `git submodule update --init --recursive`, including after
   `git clean -ffxd` removes the checked-out submodule content and other untracked files.

Consumer CI checks out the gitlink rather than cloning a separate MFTLib revision:

```yaml
- uses: actions/checkout@v4
  with:
    submodules: recursive
```

MFTLib source sits at `external/MFTLib`. On Linux, its build script drives CMake
and Ninja into the gitignored `build/linux` directory, then runs the managed Smoke tier (`TestCategory=Smoke`, see [SMOKE.md](../SMOKE.md)) against it:

```bash
bash external/MFTLib/scripts/build-linux.sh
dotnet build external/MFTLib/MFTLib/MFTLib.csproj -c Release -p:Platform=x64
dotnet build external/MFTLib/MFTLibTestExtensions/MFTLibTestExtensions.csproj -c Release -p:Platform=x64
```

On Windows, the shared script restores, locates amd64 Visual Studio MSBuild to
build the native `.vcxproj` without WOW64 redirection in host-mode CI, passes an
absolute trailing-backslash `SolutionDir` so native output lands in the submodule's
root `x64/Release` where managed builds find it, then builds the managed projects:

```powershell
.\external\MFTLib\scripts\build-windows.ps1
```

## Package contents and Linux prerequisite

MFTLib contains `lib/net10.0/MFTLib.dll`, `lib/net10.0/MFTLib.xml`,
`runtimes/win-x64/native/MFTLibNative.dll`,
`runtimes/linux-x64/native/libMFTLibNative.so`, `LICENSE.txt` and `README.md`.
MFTLib.TestExtensions contains `lib/net10.0/MFTLibTestExtensions.dll`,
`lib/net10.0/MFTLibTestExtensions.xml`, license and the same README,
and depends on exactly MFTLib 0.3.0. Both symbol packages must exist.

The Windows x64 native DLL links the Visual C++ runtime statically: Release uses
`MultiThreaded` and Debug uses `MultiThreadedDebug`. `Assert-ReleasePackages`
extracts `runtimes/win-x64/native/MFTLibNative.dll` from the package and runs
`dumpbin /dependents`, rejecting every `MSVCP*` or `VCRUNTIME*` import. Windows
system imports, including Universal CRT API sets, are allowed. Validation requires
the MSVC C++ tools: it resolves dumpbin from PATH or the Visual Studio installer.
A missing tool, failed command or output without dependency filenames fails validation.

The default WSL prerequisite is `wsl -d Ubuntu-24.04`; direct invocation of
`scripts/build-linux-native.ps1 -Distribution <name>` selects another distribution.
`scripts/check-linux-native.sh` requires x86-64 ELF, no `__gcov` symbols, no RPATH
or RUNPATH, and exports every cross-platform `MFTLibNative` entry point declared in the
managed interop sources; it prints the highest imported GLIBC and GLIBCXX versions.
See [Linux package](linux-package.md) for the build and package acceptance contract.

## Smoke checks

- Open two indexes through `BrokerSession.CreateIndexSource()`, start and catch up
  their watches, and verify `Changed` events identify each root's changes.
  Restart one index with `RescanAsync(cancellationToken)` while its sibling keeps watching;
  finish with `StopWatchingAsync(cancellationToken)` on each index and inspect the results.
- Simulate broker death and confirm terminal `WatchFaultKind.Channel` faults;
  a fresh session and new indexes supply the next connection. Check recoverable
  `Volume` and `Apply` faults separately through their recovery state events.
- The `linux-package` job validates the Release library and package on pushes to `main` and `pr-crew/merge-train/**`, and on nightly runs unless `NIGHTLY_CI` is `off`. On pull requests it skips those checks for docs-only or scanner-pin-only changes ([Linux package](linux-package.md)).
- `scripts/package-smoke` loads a saved dump from a locally packed NuGet package on Linux and Windows. The Windows smoke runs both ordinary build and RID-less publish outputs, checks the loaded DLL path, and rejects flat copies ([package smokes](linux-package.md)).
- When the job builds, its artifact `linux-native-<sha>` contains the library and acceptance output for attended inspection ([Linux package](linux-package.md)).
- The glibc floor policy states the actual imported symbol versions printed by the acceptance check ([Linux package](linux-package.md)).

## Release measurement evidence

Attach the coverage artifacts (managed TRX plus commit.txt), `windows-coverage` and
`linux-coverage`, from the nightly (or manually dispatched) `windows-coverage` and `linux-coverage` jobs that tested `<release commit>`. Verify that each `commit.txt`
holds that exact checkout commit and that the TRX `<Counters>` element carries the
total, passed, failed, and skipped counts. The Windows files are in
`MFTLib.Tests/coverage-report/`; the Linux files are in `coverage-report/`. Retain the
coverage reports with them and identify their workflow runs in
the maintainer's release checklist. Windows CI excludes admin tests; record attended admin
testing, consumer pins, and consumer results separately in the maintainer's release checklist.

### Benchmark release checklist

Use the same machine and workload as the reference for meaningful performance
comparisons; the reports record the hardware and runtime. `compare` checks the
first matching scenario's median and peak private bytes and requires matching
memory measurement methods. Timing passes when growth is at most 25 percent
or the absolute increase is at most 0.001 ms (one report display tick), including
when the baseline rounds to zero. The timing comparison line prints this absolute
allowance. Peak private bytes retains a strict 25 percent growth limit with no
absolute allowance.
A different machine's result is not a comparable release-performance verdict.
Investigate failed comparisons rather than replacing a reference to hide a
regression. These measurements are attended release work, not a CI timing gate.

The `benchmark-report` workflow normally keeps the committed report current on a quiet benchmark host
([benchmark report refresh](quality-gates.md#benchmark-report-refresh)); before a release, confirm the committed
report names the release candidate's revision or a later one with no benchmark-relevant change between them. The
recipe below is the same sequence by hand, for an attended capture or when the refresh has not run.

This recipe saves the three compact `--out` reports outside the checkout, combines
their report sections into one candidate, compares all eight scenarios, and
copies only the accepted small report into the release convention without
capturing console logs. The reference is the one committed release report in
`Benchmark/baselines/`; the release report replaces it in the same change. A scenario
the reference does not contain is reported as having no reference rather than
compared; the release report then becomes its first reference:

```powershell
$benchmark = './Benchmark/bin/x64/Release/net10.0/Benchmark.exe'
$baselineFiles = @(Get-ChildItem -LiteralPath 'Benchmark/baselines' -Filter '*.txt' -File)
if ($baselineFiles.Count -ne 1) { throw 'Expected exactly one committed release report to compare against.' }
$reference = $baselineFiles[0].FullName
$reportDirectory = Join-Path ([IO.Path]::GetTempPath()) ('mftlib-release-benchmark-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $reportDirectory | Out-Null
$indexReport = Join-Path $reportDirectory 'index.txt'
$walkReport = Join-Path $reportDirectory 'walk.txt'
$mftReport = Join-Path $reportDirectory 'mft.txt'
$candidateReport = Join-Path $reportDirectory 'release.txt'
& $benchmark index --synthetic 1000000 --iterations 5 --out $indexReport
if ($LASTEXITCODE -ne 0) { throw 'Index benchmark failed.' }
& $benchmark directory-walk --directories 32768 --files-per-directory 1 --iterations 5 --out $walkReport
if ($LASTEXITCODE -ne 0) { throw 'Directory walk benchmark failed.' }
& $benchmark mft-enumeration --synthetic 1000000 --iterations 5 --out $mftReport
if ($LASTEXITCODE -ne 0) { throw 'MFT enumeration benchmark failed.' }
$reportText = (@($indexReport, $walkReport, $mftReport) | ForEach-Object { (Get-Content -LiteralPath $_ -Raw).TrimEnd() }) -join [Environment]::NewLine
Set-Content -LiteralPath $candidateReport -Value $reportText -Encoding utf8
$referenceText = Get-Content -LiteralPath $reference -Raw
foreach ($scenario in @('exact-search', 'substring-search', 'directory-walk-sequential', 'directory-walk-parallel',
        'mft-enumeration-scan', 'mft-enumeration-rows', 'mft-enumeration-exact-name', 'mft-enumeration-substring-name')) {
    if (-not $referenceText.Contains("--- $scenario ---")) {
        Write-Output "$scenario has no reference in $reference; this release report becomes its first."
        continue
    }
    & $benchmark compare $reference $candidateReport $scenario
    if ($LASTEXITCODE -ne 0) { throw "Release comparison failed: $scenario" }
}
$measuredRevision = git rev-parse --short HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the measured revision.' }
$releaseReport = "Benchmark/baselines/$(Get-Date -Format yyyy-MM-dd)-$measuredRevision.txt"
if (Test-Path -LiteralPath $releaseReport) { throw 'Release report already exists; review it before replacing.' }
Copy-Item -LiteralPath $candidateReport -Destination $releaseReport
```

Pick the reference before copying the new report into `Benchmark/baselines/`, as the
recipe does, so a release never compares against itself. After the copy, delete the
previous report so exactly one remains.

The filename identifies the measured code revision. Review and commit the report
before the clean-tree release dry run, then validate the resulting release
commit using the existing ordered release steps. Subsequent releases compare against
it as the one committed report.
Retain temporary files only as local scratch, never as
committed logs or captures.
