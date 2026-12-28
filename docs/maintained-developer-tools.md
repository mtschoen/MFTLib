# Maintained developer tools

Only redundant code is deleted. A developer tool is not redundant because nothing
in production or CI calls it. If a tool has no CI use, CI should exercise it,
not delete it. Attended and release entry points are maintained alongside agent
and CI entry points.

The table is the maintained inventory. Add a row when adding a script, including
helper libraries and self-tests. Each row states its purpose, runner role and CI
coverage. `AgentInstructionsTests.MaintainedTools_ListEveryScript` checks the
inventory in the always-running docs job and both platform coverage suites.

**Syntax** below means the Windows job's always-running **Parse every maintained
script** step, `pwsh -NoProfile -File scripts/test-script-syntax.ps1`. It discovers
tracked and untracked/unignored files recursively under scripts/, parses
PowerShell with Parser.ParseFile and Bash with bash -n, and never executes the
target script. New script languages require an explicit parser; unsupported
languages fail. Generated ignored files are not maintained inputs. Stage intended
deletions before checking so Git's inventory reflects the change.

**Core**, **Windows**, **Linux**, and **Linux package** refer to the corresponding jobs in
.gitea/workflows/test.yml. On pull requests, behavioral steps retain their documented docs-only
skip conditions, and self-test steps also follow their
[path scopes](quality-gates.md#path-scopes); Syntax runs even for docs-only changes. A syntax check establishes
parseability, not successful elevation, publication, WSL builds, or raw-volume I/O.
Pure helpers use the offline suites named below. Orchestration-only tools may
have Syntax as their baseline coverage.

| Tool | Purpose | Who runs it | CI coverage |
| --- | --- | --- | --- |
| `scripts/QueryInstrumentationMetadata.cs` | Inspect raw PE metadata of `MFTLib.dll` for leaked query test counters, observer fields and non-shipping signatures (Windows and Linux) | test suite, release, agent via package validation | Both platform coverage jobs and companion steps (`QueryInstrumentationTests`); Windows `test-release-package-validation.ps1` |
| `scripts/Test-ReleasePackages.ps1` | Validate release ZIP assets, symbols, managed PE metadata and Windows runtime | release, agent via callers | Syntax; Windows test-release-package-validation.ps1 |
| `scripts/WindowsNativeInstructions.ps1` | Validate disassembly attribution and x64 instruction baseline | release, agent via package validation | Syntax; Windows test-release-package-validation.ps1, including synthetic instruction cases |
| `scripts/auto_bump_pull_request.sh` | Label consumer bump pull requests and request guarded auto-merge | release, CI via sync | Syntax; Linux sync_consumers.tests.sh |
| `scripts/benchmark-quiet-gate.ps1` | Wait for a full trailing window whose mean CPU and temporary-volume disk-busy percentages are within their limits, reporting window means (or an incomplete window) and individual sample peaks, counts and last readings; run alone to read the counters on a host | CI via benchmark-report, attended, agent | Syntax; Windows benchmark-report.tests.ps1, `benchmark-report` path scope (injected samples and clock); counters need the benchmark host |
| `scripts/benchmark-report-capture.ps1` | Library: run the three recipe benchmarks, compare against the committed report, replace it so one remains | CI via benchmark-report, attended | Syntax; Windows benchmark-report.tests.ps1, `benchmark-report` path scope (injected benchmark process and clock; the default process launch runs from a nested script scope against a batch-file stand-in) |
| `scripts/benchmark-report-issue.ps1` | Library: file, comment on and close the "Benchmark needed when the box is quiet" issue | CI via benchmark-report | Syntax; Windows benchmark-report.tests.ps1, `benchmark-report` path scope (injected API seam) |
| `scripts/benchmark-report-refresh.ps1` | Decide whether main moved, then gate, capture and publish the report as the report bot | CI benchmark-report workflow, attended | Syntax; Windows benchmark-report.tests.ps1, `benchmark-report` path scope (decision and orchestration); git push and API calls need the forge |
| `scripts/benchmark-report-workflow.tests.sh` | Assert the benchmark-report trigger shape, runner label, tokens and CI ignore lists, with negative controls | agent, CI | Syntax; Linux Test the benchmark report workflow (`benchmark-report` path scope) |
| `scripts/benchmark-report.tests.ps1` | Exercise the quiet gate, capture, skip decision, issue helper and orchestration offline | agent, CI | Syntax; Windows Test benchmark report tooling (`benchmark-report` path scope) |
| `scripts/publish-test-report-summary.sh` | Generate the nightly test report on main's fetched tip and decide whether to publish it | CI publish-report, agent via workflow tests | Syntax; Linux Test the benchmark report workflow (`benchmark-report` path scope, offline publication ordering) |
| `scripts/build-linux-native.ps1` | Build and validate Linux release native library through WSL | release | Syntax; WSL orchestration is hand-run |
| `scripts/build-linux.sh` | Build Release Linux native library and the native parse demo beside it, then the managed Smoke tier | agent, release, CI | Syntax; Linux package build step; Linux native-build-cache.tests.sh supplied-output cases |
| `scripts/build-windows.companion.tests.ps1` | Check the query-instrumentation companion's TRX counters, project wiring and define-constant guards; dot-sourced by `build-windows.tests.ps1` | agent, CI | Syntax; Windows Test Windows build script (through `build-windows.tests.ps1`) |
| `scripts/build-windows.ps1` | Restore and build native, native parse demo and managed Windows projects | attended, agent, release, CI | Syntax; Windows build-windows.tests.ps1 (including supplied-output cases) and coverage build |
| `scripts/build-windows.native-coverage.tests.ps1` | Check native-coverage.ps1 through the shared child protocol, its Cobertura report assertion and its runsettings; dot-sourced by `build-windows.tests.ps1` | agent, CI | Syntax; Windows Test Windows build script (through `build-windows.tests.ps1`) |
| `scripts/build-windows.release-caller.tests.ps1` | Check release.ps1 dry runs against command doubles with a passing and a failing Clean; dot-sourced by `build-windows.tests.ps1` | agent, CI | Syntax; Windows Test Windows build script (through `build-windows.tests.ps1`) |
| `scripts/build-windows.project-contract.tests.ps1` | Check native project settings, build-ordering references and the x64-only platform declarations; dot-sourced by `build-windows.tests.ps1` | agent, CI | Syntax; Windows Test Windows build script (through `build-windows.tests.ps1`) |
| `scripts/build-windows.native-items.tests.ps1` | Check Linux native library selection and copy-to-output through MSBuild evaluation; dot-sourced by `build-windows.tests.ps1` | agent, CI | Syntax; Windows Test Windows build script (through `build-windows.tests.ps1`) |
| `scripts/build-windows.assertion-helpers.tests.ps1` | Check the shared assertion helpers: failure paths, literal matching, collection mode and state reset; dot-sourced by `build-windows.tests.ps1` | agent, CI | Syntax; Windows Test Windows build script (through `build-windows.tests.ps1`) |
| `scripts/build-windows.tests.ps1` | Check build discovery, callers and project outputs | agent, CI | Syntax; Windows Test Windows build script |
| `scripts/changed-files.sh` | Classify docs and pin-only changes and tooling self-test path scopes | agent, CI via preflight | Syntax; Core ci-preflight.tests.sh |
| `scripts/check-linux-native.sh` | Validate ELF architecture, exports, paths and runtime floors | agent, release, CI | Syntax; Linux package check-linux-native.tests.sh and real library check |
| `scripts/check-linux-native.tests.sh` | Exercise native acceptance rules with offline command doubles | agent, CI | Syntax; Linux package Test Linux native acceptance checks |
| `scripts/ci-aislop.ps1` | Run pinned scanner and retain diagnostic evidence | agent, CI | Syntax; Windows ci-aislop.tests.ps1; aislop quality-gate workflow |
| `scripts/ci-aislop.tests.ps1` | Regress scanner execution and evidence | agent, CI | Syntax; Windows Test pinned aislop checkout gate |
| `scripts/ci-changed-files.sh` | Adapt CI event revisions to the changed-path classifier | CI | Syntax; Core ci-preflight.tests.sh |
| `scripts/ci-post-clean-destructive.ps1` | Verify initialization in a destructively cleaned disposable checkout | CI, agent in disposable checkout | Syntax; Windows ci-post-clean-destructive.tests.sh and main-push post-clean step |
| `scripts/ci-post-clean-destructive.tests.sh` | Regress the destructive post-clean verification against a throwaway repository with real PowerShell and Git (Windows only) | agent, CI | Syntax; Windows Test the post-clean verification script |
| `scripts/ci-preflight.tests.sh` | Regress local dispatcher, classifier and workflow wiring | agent, CI | Syntax; Core Test the CI preflight dispatcher |
| `scripts/ci-preflight.tests.dispatcher.sh` | Regress dispatcher argument handling, gate outcomes and selection-only runs | agent, CI via ci-preflight.tests.sh | Syntax; Core Test the CI preflight dispatcher |
| `scripts/ci-preflight.tests.classifier.sh` | Regress docs-only and pin-only classification and the path scope rules | agent, CI via ci-preflight.tests.sh | Syntax; Core Test the CI preflight dispatcher |
| `scripts/ci-preflight.tests.gate_selection.sh` | Regress local changed-from gate selection by path scope | agent, CI via ci-preflight.tests.sh | Syntax; Core Test the CI preflight dispatcher |
| `scripts/ci-preflight.tests.real_executor.sh` | Regress the real executor with the external launchers doubled | agent, CI via ci-preflight.tests.sh | Syntax; Core Test the CI preflight dispatcher |
| `scripts/ci-preflight.tests.ci_changed_files.sh` | Regress classifier failure containment and the CI changed-files detector | agent, CI via ci-preflight.tests.sh | Syntax; Core Test the CI preflight dispatcher |
| `scripts/ci-preflight.tests.local_adapter.sh` | Regress the local changed-paths adapter against a real merge-base checkout | agent, CI via ci-preflight.tests.sh | Syntax; Core Test the CI preflight dispatcher |
| `scripts/ci-preflight.tests.workflow.sh` | Regress structural workflow checks | agent, CI via ci-preflight.tests.sh | Syntax; Core Test the CI preflight dispatcher |
| `tools/check_workflow.py` | Validate `test.yml` job conditions, commands, dependencies, cache wiring and step guards, and `macos-tests.yml` triggers, gates, commands and alert job, through parsed YAML (Python with PyYAML) | agent, CI via preflight tests | Core ci-preflight.tests.sh |
| `tools/workflow_steps.py` | Define job conditions and validate step guards, package, coverage-floor and reporting workflow contracts | agent, CI via workflow checker | Core ci-preflight.tests.sh |
| `tools/workflow_core.py` | Validate the core job's operating-system neutrality, shared caches, test run, advisory coverage and timing contracts, and the job display names | agent, CI via workflow checker | Core ci-preflight.tests.sh |
| `tools/test_check_workflow.py` | Exercise structural workflow invariants and negative controls offline | agent, CI via preflight tests | Core ci-preflight.tests.sh |
| `scripts/coverage-child.ps1` | Run and monitor coverage children using explicit completion evidence | attended, agent via coverage callers | Syntax; Windows test-native-coverage-elevated.ps1 |
| `scripts/coverage-linux.sh` | Collect Linux native and managed coverage (the native parse demo is built beside the coverage library); run the query-instrumentation companion with `--query-instrumentation-only`, adding `--release-native` to reuse the Release library | agent, CI | Syntax; Linux and Linux coverage Run query instrumentation tests; Linux coverage Run coverage; Linux native-build-cache.tests.sh supplied-output cases |
| `scripts/coverage-log.ps1` | Incrementally stream coverage logs, retaining partial lines | attended, agent via coverage children | Syntax; Windows test-native-coverage-elevated.ps1 |
| `scripts/guarded-child.ps1` | Run a PowerShell child with redirected logs, an optional heartbeat and a kill-tree guard | CI via Windows coverage | Syntax; Windows test-native-coverage-elevated.ps1 |
| `scripts/coverage-status.ps1` | Validate measurements and choose coverage status | agent, CI via publisher | Syntax; Windows test-coverage-status.ps1 |
| `tools/query_instrumentation_trx.py` | Validate query-instrumentation TRX counters and outcomes, and report their totals | Windows and Linux query-instrumentation runners, agent | Windows build-windows.tests.ps1; Core Test query instrumentation TRX validation |
| `tools/test_query_instrumentation_trx.py` | Exercise missing, malformed and invalid TRX files and valid counters through the validator command line | agent, CI | Core Test query instrumentation TRX validation; Windows build-windows.tests.ps1 through the PowerShell caller |
| `tools/generate_test_report.py` | Generate the deterministic CI summary from TRX and Cobertura artifacts | CI publish-report, agent with explicit output path | Core Test summary report generator |
| `tools/coverage_decrease.py` | List the coverage measurements 0.1 points or more below the previous generated report or the recorded figures, for the nightly decrease issue | CI publish-report, agent | Core Test the coverage decrease tool |
| `tools/test_coverage_decrease.py` | Exercise the decrease rule, its tolerance and command line offline | agent, CI, local preflight | Core Test the coverage decrease tool |
| `tools/coverage_floor.py` | Fail when a nightly coverage figure from the Windows and Linux coverage artifacts is below its threshold in `tools/nightly-coverage-floors.json`, or missing or unreadable; cross-platform Python standard library | CI coverage-floor, agent | Core Test the coverage floor tool |
| `tools/combine_coverage.py` | Merge the Windows and Linux coverlet JSON into one exact combined managed line and branch figure, refusing reports from different commits or that do not line up, and listing methods whose branch sets differ; cross-platform Python standard library | CI coverage-floor, CI publish-report, agent | Core Test the coverage combiner |
| `tools/native_line_coverage.py` | Count the Windows native covered and total class lines of the native Cobertura report, for the coverage floor and the generated report; exercised by their tests | CI coverage-floor, CI publish-report | Core Test the coverage floor tool |
| `tools/test_combine_coverage.py` | Exercise exact line and branch merging, path normalization, shared sources, mismatches and malformed reports offline | agent, CI, local preflight | Core Test the coverage combiner |
| `tools/test_coverage_floor.py` | Exercise each figure's threshold, missing and malformed figures and the thresholds file offline | agent, CI, local preflight | Core Test the coverage floor tool |
| `tools/nightly_alert_issue.py` | File, comment on and close the "Nightly test run failed" issue from the nightly job results, or (`decrease`) file or comment on "Nightly coverage decreased", or (`macos`) file, comment on and close "Nightly macOS test run failed" from the macOS test job result; lists the figures below their thresholds that the coverage-floor job reports; Python standard library, so it runs on Windows and Linux | CI nightly-alert, CI publish-report, `macos-tests.yml` macos-alert (nightly, opt-in) | Core Test the nightly alert script (`nightly-alert` path scope, injected API seam) |
| `tools/test_nightly_alert_issue.py` | Regress the nightly alert issue decisions and the forge client offline | agent, CI, local preflight | Core Test the nightly alert script (`nightly-alert` path scope) |
| `tools/test_generate_test_report.py` | Exercise summary counts, coverage, provenance and invalid inputs offline | agent, CI, local preflight | Core Test summary report generator |
| `tools/verified_tree.py` | Name the merge-train run that already passed every `test.yml` job on a main push's exact tree, failing open | CI detector step on main pushes | Core Test the verified-tree lookup |
| `tools/test_verified_tree.py` | Exercise the lookup's matching and refusals with a faked forge client | agent, CI, local preflight | Core Test the verified-tree lookup |
| `tools/ci-preflight.sh` | Run the local CI gate dispatcher over selected scopes, reporting unavailable host gates | agent, attended | Core ci-preflight.tests.sh; not covered by Syntax, which scans scripts/ only |
| `init.ps1` | Restore a checkout, check prerequisites and optionally build (Windows) | attended, agent, CI | Windows init.tests.ps1 (Pester); ci-post-clean-destructive.ps1 on main pushes; not covered by Syntax |
| `init.bat` | Launch init.ps1 from cmd | attended | Windows init.tests.ps1 (Pester real launches) and ci-post-clean-destructive.ps1 on main pushes; not covered by Syntax |
| `init.sh` | Restore a checkout, check prerequisites and optionally build (Linux) | attended, agent, CI | Linux init.tests.sh and Verify Linux init Release x64 output step; not covered by Syntax |
| `scripts/consumer_inputs.sh` | Library and replay CLI: decide whether a commit range changed any path a consumer builds, and list which of the last commits would bump | release, CI via sync, agent | Syntax; Linux sync_consumers.tests.sh (every input path and ignored path) |
| `scripts/expected_consumers.sh` | Read and validate the expected-consumers list (`scripts/expected_consumers.txt`) and report differences from the consumers found | release, CI via sync | Syntax; Linux sync_consumers.tests.sh |
| `scripts/mftlib_submodules.sh` | Resolve consumer submodule repository identities | release, CI via sync | Syntax; Linux sync_consumers.tests.sh |
| `scripts/native-build-cache-key.sh` | Compute the exact CI cache key for a native build output | CI, agent | Syntax; the `.gitea/actions/native-build-cache` key step; Linux native-build-cache.tests.sh |
| `scripts/native-build-cache.tests.sh` | Pin the key input list and regress key sensitivity and the supplied-output build inputs | agent, CI | Syntax; Linux Test the native build cache (`native-build-cache` path scope) |
| `scripts/native-coverage-elevated.ps1` | Elevate native coverage and stream its result | attended, agent | Syntax; Windows test-native-coverage-elevated.ps1 |
| `scripts/native-coverage.ps1` | Build and instrument Debug native code, report coverage and assert the report holds an `MFTLibNative` package with covered lines; `-TestFilter` narrows the collected tests | attended, agent, CI | Syntax; Windows build-windows.tests.ps1 caller and report fixtures; Windows Measure native coverage |
| `scripts/added-lines-report.sh` | Write the pull request's uncovered added lines (diff-cover over the core run's Cobertura file) to the job summary, advisory | CI added-lines job | Syntax; Core Test the added-lines report script |
| `scripts/added-lines-report.tests.sh` | Regress the added-lines report decisions offline with a fake tool; when `diff-cover` is on PATH (the runner-pinned 12.0.0 in the Linux runner image), also run the real tool on a temporary git repository to pin its Markdown output contract | agent, CI, local preflight | Syntax; Core Test the added-lines report script (`added-lines` path scope) |
| `scripts/post-coverage-status.ps1` | Publish the nightly coverage verdict to the forge | CI | Syntax; Windows test-coverage-status.ps1 tests delegated logic; Windows coverage (nightly) Post coverage status runs the adapter |
| `tools/post_advisory_coverage.py` | Post the core run's managed coverage as the advisory `pr-crew/coverage` status, always success, naming the measuring system; Python standard library | CI | Core Test the advisory coverage status and Post advisory coverage status (pull requests and merge-train pushes) |
| `tools/test_post_advisory_coverage.py` | Exercise the posted description, unreadable measurements and delivery failure offline | agent, CI, local preflight | Core Test the advisory coverage status |
| `tools/trx_outcomes.py` | Fail on a skipped core test that `tools/core-skipped-tests.txt` does not name with a reason; tell a failed coverage collection from failed tests for `run-tests-linux.sh` | CI, agent, local preflight | Core Test the skipped-test check and Fail on a skipped core test |
| `tools/test_trx_outcomes.py` | Exercise skipped, allowed, malformed and incomplete TRX files offline | agent, CI, local preflight | Core Test the skipped-test check |
| `scripts/run-tests-core.sh` | Run the core selection through the host system's own test script, and describe the host to the workflow | agent, CI | Syntax; Core Test the core test entry point and Run the core tests |
| `scripts/run-tests-core.tests.sh` | Regress the per-system dispatch, the Linux and macOS filters and coverage arguments and the collection-failure fallback with command doubles | agent, CI, local preflight | Syntax; Core Test the core test entry point (`core-tools` path scope) |
| `scripts/release.ps1` | Build, validate, package and smoke a release, then stop (`-DryRun`, the rehearsal) or publish (`-Publish`) | release, attended | Syntax; Windows test-release-notes.ps1, test-release-package-validation.ps1 and build-windows.tests.ps1 |
| `scripts/run-coverage.ps1` | Collect managed coverage with optional elevated tests | attended, agent, release, CI | Syntax; Windows test-native-coverage-elevated.ps1; Windows coverage (nightly) Run coverage |
| `scripts/script-syntax.tests.ps1` | Prove script discovery, rejection and non-execution | agent, CI | Syntax; Windows Test script syntax gate |
| `scripts/run-tests-linux.sh` | Build the Release Linux native library and run a test selection without DumpFile tests (`--selection core`, `os-specific` or `all`), with managed coverage only when `--coverage` is given | agent, CI | Syntax; Core run-tests-core.tests.sh; Linux Run the operating-system-specific tests |
| `scripts/run-tests-macos.sh` | Build the Release native library for macOS and run a test selection (`--selection core`, `os-specific` or `all`, the default), or only its DumpFile tests with `--dump-file`, with managed coverage only when `--coverage` is given | agent, CI | Syntax; Core run-tests-core.tests.sh; `macos-tests.yml` Test (macOS) (nightly, opt-in) |
| `scripts/run-tests.ps1` | Build Release x64 and run a test selection without RequiresAdmin or DumpFile tests (`-Selection Core`, `OsSpecific` or `All`) with managed coverlet; `-NoCoverage` disables coverlet | agent, CI | Syntax; Windows build-windows.tests.ps1 (delegation), test-coverage-status.ps1 (in-process launcher modes) and Run the operating-system-specific tests |
| `scripts/smoke-package-linux.sh` | Verify Linux package-native resolution through a local consumer | agent, release, CI | Syntax; Linux package Smoke test the package |
| `scripts/smoke-package-windows.ps1` | Verify Windows build and RID-less publish package resolution | agent, release, CI | Syntax; Windows Smoke Windows NuGet native resolution |
| `scripts/sync_consumers.sh` | Check discovered consumers against the expected-consumers list, then publish gitlink updates and pull requests, or stay dormant | release, CI hourly and on manual dispatch on exact `refs/heads/main`, serialized, with main's tip; `--dry-run` detects work, using `scripts/consumer_inputs.txt` to skip input-equivalent pins except open bumps on dispatch | Syntax; Linux sync_consumers.tests.sh |
| `scripts/sync_consumers_transport.sh` | Gitea REST reads of consumer files, gitlinks and candidates, and the token-owner lookups | release, CI via sync_consumers.sh | Syntax; Linux sync_consumers.tests.sh |
| `scripts/sync_consumers_pull_requests.sh` | Find, open and refresh the bump pull request of one consumer | release, CI via sync_consumers.sh | Syntax; Linux sync_consumers.tests.sh |
| `scripts/sync_consumers_bump.sh` | Compare pins, commit the gitlink bump and push it for one consumer | release, CI via sync_consumers.sh | Syntax; Linux sync_consumers.tests.sh |
| `scripts/sync_consumers_discovery.sh` | Discover consumers read-only and run the bump loop over the plan | release, CI via sync_consumers.sh | Syntax; Linux sync_consumers.tests.sh |
| `scripts/sync_consumers.tests.sh` | Regress consumer discovery, the expected-consumers list, hourly batching, the dry run and pin updates offline | agent, CI | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.assertions.sh` | Regress fixture Git isolation and the assertion helpers offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.fixtures.sh` | Regress fixture repositories and the shared MFTLib history setup offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.doubles.sh` | Regress the Gitea transport doubles and the helpers that run main against them offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.unit.sh` | Regress pure helpers and the refresh of an existing pull request offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.pull_request_transport.sh` | Regress transport-level HTTP status handling and endpoint choice offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.auto_bump.sh` | Regress label and guarded auto-merge against a fake Gitea at curl offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.main_run.sh` | Regress bot identity, full main runs against fixture repositories and list reading offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.existing_branch.sh` | Regress rebuild versus append of an existing bump branch offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.hourly_batching.sh` | Regress hourly batching, the dry run and consumer-input skipping offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/sync_consumers.tests.workflow.sh` | Regress sync workflow trigger and job wiring offline | agent, CI via sync_consumers.tests.sh | Syntax; Linux Test the consumer sync script |
| `scripts/test-agent-instructions.sh` | Restore, build and run managed instruction guards | agent, CI | Syntax; docs job |
| `scripts/test-assertions.ps1` | Library: the shared assertion helpers (`Assert-Equal`, `Assert-True`, `Assert-Contains`, literal `Assert-Throws`) that throw on the first failure, or with `Enable-AssertionCollection` report every failure in one run; dot-sourced by the PowerShell test scripts | agent, CI | Syntax; Windows build-windows.tests.ps1, ci-aislop.tests.ps1, test-coverage-status.ps1, test-native-coverage-elevated.ps1, benchmark-report.tests.ps1 |
| `scripts/test-coverage-status.ps1` | Regress coverage validation and publication decisions offline | agent, CI | Syntax; Windows Test coverage status guard |
| `scripts/test-native-coverage-elevated.ps1` | Regress child protocol, streaming and coverage callers | agent, CI | Syntax; Windows Test shared coverage child runner |
| `scripts/test-native-coverage-elevated.target-execution.ps1` | Check target execution, argument transport and guarded child cases; dot-sourced by `test-native-coverage-elevated.ps1` | agent, CI | Syntax; Windows Test shared coverage child runner (through `test-native-coverage-elevated.ps1`) |
| `scripts/test-native-coverage-elevated.child-monitor.ps1` | Check the completion monitor, real child process and live-stream cases; dot-sourced by `test-native-coverage-elevated.ps1` | agent, CI | Syntax; Windows Test shared coverage child runner (through `test-native-coverage-elevated.ps1`) |
| `scripts/test-native-coverage-elevated.log-tailer.ps1` | Check incomplete-line retention and final draining of the log tailer; dot-sourced by `test-native-coverage-elevated.ps1` | agent, CI | Syntax; Windows Test shared coverage child runner (through `test-native-coverage-elevated.ps1`) |
| `scripts/test-native-coverage-elevated.callers.ps1` | Check the run-coverage.ps1 and native-coverage-elevated.ps1 caller migration and status propagation; dot-sourced by `test-native-coverage-elevated.ps1` | agent, CI | Syntax; Windows Test shared coverage child runner (through `test-native-coverage-elevated.ps1`) |
| `scripts/test-native-coverage-elevated.non-elevated-smokes.ps1` | Check the non-elevated native, managed and failing-target smokes; dot-sourced by `test-native-coverage-elevated.ps1` | agent, CI | Syntax; Windows Test shared coverage child runner (through `test-native-coverage-elevated.ps1`) |
| `scripts/test-native-coverage-elevated.elevation-prompt.ps1` | Check the elevation heads-up popup seam and the single elevated-start seam; dot-sourced by `test-native-coverage-elevated.ps1` | agent, CI | Syntax; Windows Test shared coverage child runner (through `test-native-coverage-elevated.ps1`) |
| `scripts/test-query-instrumentation.ps1` | Restore, build and run the isolated `QueryTestInstrumentation=true` companion suite and verify native copies and TRX counts (Windows only; Linux runs the companion through `scripts/coverage-linux.sh --query-instrumentation-only`) | agent, release, CI | Syntax; Windows `build-windows.tests.ps1`; Windows `Run query instrumentation tests` step |
| `scripts/test-release-notes.ps1` | Regress release URL, notes and publication failure handling offline | agent, release, CI | Syntax; Windows test-release-offline.sh |
| `scripts/test-release-offline.sh` | Run offline release validation suites | agent, release, CI | Syntax; Windows Test offline release guards |
| `scripts/test-release-package-validation.ps1` | Regress package requirements and native rejection controls | agent, release, CI | Syntax; Windows offline release guards and Windows package smoke native integration |
| `scripts/test-release-package-validation.fixtures.ps1` | Build package, symbol package and compiled assembly fixtures and the rejection assertion; dot-sourced by `test-release-package-validation.ps1` | agent, release, CI | Syntax; Windows offline release guards (through `test-release-package-validation.ps1`) |
| `scripts/test-release-package-validation.native-integration.ps1` | Run the attended packaged native instruction regression (`-NativeIntegration`); dot-sourced by `test-release-package-validation.ps1` | agent, release, CI | Syntax; Windows package smoke native integration |
| `scripts/test-release-package-validation.assembly-metadata.ps1` | Check managed assembly metadata: signature variants, unreadable and wrongly identified libraries, missing owner type and the instrumented negative control; dot-sourced by `test-release-package-validation.ps1` | agent, release, CI | Syntax; Windows offline release guards (through `test-release-package-validation.ps1`) |
| `scripts/test-release-package-validation.native-inspection.ps1` | Check native instruction baselines, disassembly rows, dependency rejection and dumpbin failures; dot-sourced by `test-release-package-validation.ps1` | agent, release, CI | Syntax; Windows offline release guards (through `test-release-package-validation.ps1`) |
| `scripts/test-release-package-validation.package-entries.ps1` | Check each missing package entry and every malformed symbol package; dot-sourced by `test-release-package-validation.ps1` | agent, release, CI | Syntax; Windows offline release guards (through `test-release-package-validation.ps1`) |
| `scripts/test-script-syntax.ps1` | Parse the discovered script set without running it | agent, CI | Syntax; Windows script-syntax.tests.ps1 |
| `scripts/init.tests.sh` | Offline regression of `init.sh` against command doubles: worktree-only mode, restore and native build failures, the managed Smoke tier order and arguments | agent, CI | Syntax; Linux Test Linux init (`init` path scope) |
| `scripts/init.tests.ps1` | Pester 6 tests of `init.ps1` branch logic, exit paths and worktree-only mode with mocked commands, plus real `init.bat` and native-error-preference launches | agent, CI | Syntax; Windows Test init.ps1 in process (Pester) (`init-pester` path scope) |
| `scripts/test-init-pester.ps1` | Run `init.tests.ps1` in one process; fail clearly when Pester 6 is absent | agent, CI | Syntax; Windows Test init.ps1 in process (Pester) (`init-pester` path scope) |
| `scripts/windows-tools.ps1` | Discover checked Windows build and inspection tools | attended, agent, release via callers | Syntax; Windows build-windows.tests.ps1 |
| `scripts/package-smoke/PackageSmoke.csproj` | Load and validate an MFT dump as a package consumer | agent, release, CI via smoke scripts | Windows and Linux package smoke steps |
| `SampleProgram.Direct/SampleProgram.Direct.csproj` | Direct volume and dump command-line sample | attended, agent | Both platform coverage jobs: DirectArgumentsTests and DirectHostTests |
| `VolumeAccuracy/VolumeAccuracy.csproj` | Volume accuracy check, `VolumeAccuracy.exe DRIVE [--examples N] [--report PATH] [--compare-last-write] [--include-freed]`: compare a directory walk of a real volume with MFTLib's rows and count unexplained differences ([volume accuracy check](volume-accuracy.md)); gates 0.3 on drive E | attended (elevated, real volume), agent over synthetic sources | Both platform coverage jobs: AccuracyComparerTests (pure classification over synthetic inputs) and VolumeAccuracyHostTests (scripted MFT source rooted at a temporary directory, real walk and restat, fixed clock; argument parsing, the exit codes 2 and 1 for a command-line error and an unattended unelevated run); the real-volume run is attended |
| `SampleProgram.Watch/SampleProgram.Watch.csproj` | Broker-backed index and watch command-line sample | attended, agent | Both platform coverage jobs: WatchArgumentsTests and WatchHostTests |
| `Benchmark/Benchmark.csproj` | `index`: packed-index queries, including a five-name `FileIndexSet.SearchExactNames` median with its differing-row count against per-name search; `index-storage`: synthetic MFT block storage report (row, name-entry, name-pool, bucket, posting and delta usage plus scan-write, completion and posting-rebuild times); `index-pipeline`: completion, posting rebuild, metadata/name row-pass and nested full-path medians, path allocations and whole-pipeline peak memory; `index-write`: independent write-phase medians (production transfer, name interning, empty-name row write, access scope and UTF-16 append) and whole-process peak memory; `compare`: saved timing and private-memory regression gate; `native-timings`: native parse phases; `directory-walk`: sequential/parallel walks over a generated tree; `mft-enumeration`: records per second for the dump-source `FileIndex` scan, the unfiltered row pass, exact/substring name searches, and the filtered, exact-name, subtree, search-all, children, exact-many and small-index query shapes; `index-growth`: watch growth of a synthetic MFT block, phase by phase for a verbatim and a compacting delta growth, and a burst of creates through the journal apply path (reported, not a release gate) | developer, release, agent | Both platform coverage jobs: BenchmarkRunnerTests, including isolated worker/report round trips and fail-closed memory parsing, generated-tree rows, both walk modes, fake-clock reports, storage report usage/counts and argument validation (`BenchmarkRunnerTests.IndexStorage.cs`), pipeline checksums/argument validation and cleanup, independent write-phase medians/memory fields and argument validation (`BenchmarkRunnerTests.IndexWrite.cs`), and MFT enumeration report shape, stepping-clock medians, fixture match counts, worker requests and generated-dump cleanup, and growth phase, mix and burst report shape on a stepping clock with argument validation and pause arithmetic |

## Local checks

On Windows with PowerShell 7 and Git Bash:

    bash tools/ci-preflight.sh --only scripts --only preflight-tests

On Linux, run the offline native acceptance regression directly:

    bash scripts/check-linux-native.tests.sh

The existing linux-package preflight scope includes that regression before its
real build/check/smoke. The scripts preflight scope reports Windows parser gates
unavailable on Linux. A provisioned PowerShell host can also run the two syntax
commands directly. Missing parser prerequisites are failures, not passing checks.

Run the always-on inventory and instruction checks through:

    bash scripts/test-agent-instructions.sh

See [CI and quality gates](quality-gates.md), [coverage procedures](development-coverage.md),
[Linux package](linux-package.md), and [attended runs](elevation.md) for operational details.
