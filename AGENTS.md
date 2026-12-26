# AGENTS.md

@PLAN.md

This file is the cross-tool source of truth for coding agents working in this repository. Tool-specific instruction files (`CLAUDE.md`, etc.) import it via `@AGENTS.md`.

Each linked docs page holds the full contract for its area: open it before you change that area.

## No backward compatibility

MFTLib has never shipped to an external consumer. file-wizard and git-wizard are its only consumers; they are dogfooding projects and are migrated in their pin-bump pull requests. Breaking changes are the purpose of 0.3.0.

- A breaking change is never a cost, a risk, or a trade-off. Do not list it as one in a plan, a specification, a review, or a pull request, and do not weigh it when choosing between designs.
- Delete in place. Do not keep old overloads, `[Obsolete]` members, flags or enum members that preserve previous behavior, transitional wire fields, dual read paths, or a parameter "in case a caller needs it".
- A constant or format that changes does not need version-bump ceremony for its own sake. A cache block in an old format is discarded and the root cold-scans.
- Describe what each consumer must change as plain migration work, listed by file.
- Do not ask the owner whether to preserve compatibility. The answer is no.

## Build Commands

**Use MSBuild with `-p:Platform=x64` for the native C++ DLL**, and `dotnet build` for managed projects:

```bash
# Build native and managed Release|x64 projects
.\init.ps1 -Build

# Build only (restore + native + managed, without checkout initialization)
.\scripts\build-windows.ps1

# Build the managed library (or one sample)
dotnet build MFTLib/MFTLib.csproj -c Release -p:Platform=x64
dotnet build SampleProgram.Watch\SampleProgram.Watch.csproj -c Release -p:Platform=x64
```

`dotnet build` cannot build `.vcxproj`. `scripts/windows-tools.ps1` owns checked Visual Studio discovery (including BuildTools). `scripts/build-windows.ps1` owns restore and the Windows build recipe: amd64 MSBuild, an absolute trailing-backslash `SolutionDir`, then managed builds. Native output lands in root `x64/<Configuration>`. Init passes `-NoRestore` after its successful restore; release checks Clean, then restores through coverage's shared build.

### NuGet packaging

```bash
# Pack through .\scripts\release.ps1 -DryRun (the rehearsal; -Publish releases): it builds the linux-x64 library in WSL, which a bare
# dotnet pack lacks and Test-ReleasePackages.ps1 rejects ([Linux package](docs/linux-package.md))

# Publish to nuget.org, with MFTLib before its exact-version test dependency
dotnet nuget push "MFTLib\bin\x64\Release\MFTLib.*.nupkg" --api-key YOUR_API_KEY --source https://api.nuget.org/v3/index.json
dotnet nuget push "MFTLibTestExtensions\bin\x64\Release\MFTLib.TestExtensions.*.nupkg" --api-key YOUR_API_KEY --source https://api.nuget.org/v3/index.json
```

### Running the sample programs

Direct local-volume runs need admin rights (raw volume access) and **self-elevate** via `IElevationProvider`; Direct dump runs need none. Watch is unelevated, its broker elevates, and it prints to the console.

**Run the compiled .exe directly** for UAC:

```bash
.\SampleProgram.Direct\bin\x64\Release\net10.0\SampleProgram.Direct.exe scan C:
cat .\SampleProgram.Direct\bin\x64\Release\net10.0\output.log
```

`dotnet <sample>.dll` cannot self-elevate. [Attended and unattended runs](docs/elevation.md): `MFTLIB_SAMPLE_UNATTENDED=1` suppresses the elevation dialog and UAC prompt. If the command requires elevation and the process is not elevated, it exits 1.

### Test coverage

[Fast check](SMOKE.md): `--filter TestCategory=Smoke` is the agent floor; the full suite is the bar.

[Coverage procedures](docs/development-coverage.md): run `.\scripts\run-coverage.ps1` (admin/UAC) or `.\scripts\run-coverage.ps1 -NonInteractive` (headless). Native coverage: `./scripts/native-coverage.ps1` or `./scripts/native-coverage.ps1 -HtmlReport`. USN tests need admin; `scripts/native-coverage-elevated.ps1` self-elevates and streams `native-coverage-elevated.log`.

[Coverage status gate](docs/development-coverage.md): nightly gate; >10-point drops from main, zero-hit tested namespaces, and failed or missing reports fail closed. Extend the namespace list and `scripts/test-coverage-status.ps1` fixtures for new tested namespaces.

### Test isolation

[Native delegate isolation](docs/test-isolation.md): every test class referencing process-global hooks in `MFTLibNative.Hooks`, `FileUtilities.Hooks`, `Kernel32.Hooks`, their `ResetToDefaults`, or any `NativeTestHooks` member must have class-level `[DoNotParallelize]`, cleanup resets, and one explicit control-code dispatcher when a scenario needs multiple `DeviceIoControl` operations. Resets do not isolate. Run `NativeSeamIsolationTests` on Windows and Linux. Stress with 32 ClassLevel MSTest workers and existing `scripts/coverage-linux.sh` exclusions; never add exclusions.

[Wall-clock ban](docs/test-isolation.md): `MFTLib.Tests/BannedSymbols.txt` bans real time in MFTLib.Tests and MFTLibTestExtensions as build error RS0030. Inject `TimeProvider` and advance a `FakeTimeProvider`; await the signal instead of sleeping or polling. Never suppress RS0030 or exempt a site.

[Core selection](docs/quality-gates.md): tests bound to one operating system carry `[OSCondition]` and `[TestCategory("OsSpecific")]`.

[Explicit cache ownership](docs/test-isolation.md): cached opens require a nonblank application-owned `CacheDirectory` and non-null `Root`, and tests pass owned temporary paths. `Disabled` opens ignore cache paths; dump sources reject `Root` and cache options.

[Journal isolation](docs/test-isolation.md): test assemblies call `MFTLibTestExtensions.JournalIsolation.ForbidLiveJournalReads()` from a module initializer. Activation is one-way/idempotent, has no reset and is not inherited by children; an assembly reference alone does not activate it. It returns "cannot say", not an exception or a live fallback. Synchronize mutable observations because callbacks can overlap across volumes. Journal override scopes are process-global; nesting/overlap throws `InvalidOperationException`. MFTLib.Tests installs observations through `JournalIsolation.OverrideJournalWindow` directly; explicit live-reader tests pass a private `ReadLive`.

## Cleaning the working tree

[Clean-tree invariant](docs/checkout-maintenance.md): `git clean -ffxd` must be safe before new work. Nothing unrecoverable lives here: files are tracked and pushed or reproducible; machine-only valuable files belong outside the tree. Never add files that satisfy neither rule. Regenerate agent files after cleaning or an aislop upgrade with `aislop hook install claude --project`. Aislop history is disposable; the gate is absolute `failBelow: 100`.

[Restore after cleaning](docs/checkout-maintenance.md): Windows uses `git clean -ffxd && .\init.ps1` or `git clean -ffxd && .\init.ps1 -Build` (keep `.\` prefix; cmd uses `init.bat`). Linux uses `git clean -ffxd && ./init.sh` or `git clean -ffxd && ./init.sh --build`. Restore is idempotent; build adds native plus managed Release|x64 on Windows. Init checks, never installs, prerequisites (compilers, SDKs, aislop, coverage tools).

## CI and quality gates

[CI rules](docs/quality-gates.md): `.gitea/workflows/test.yml` runs `windows`, `linux`, `docs` and `linux-package` on PRs, main and merge-train pushes; `windows` and `linux` run `scripts/run-tests.ps1` and `scripts/run-tests-linux.sh`, excluding `DumpFile` (advisory coverage on PR/merge-train only; main passes `-NoCoverage`, no status). Nightly runs full coverage and `DumpFile` (tag dump-file tests `[TestCategory("DumpFile")]`) and comments on coverage drops. Branch protection requires `*`: every PR check, including `test / docs`, must succeed or skip. Fix runner PATH/pwsh and `DOTNET_INSTALL_DIR` at the service, never in workflow steps.

`TEST-REPORT.md` is generated on main by CI and never edited in a pull request.

`Benchmark/baselines/` keeps its one committed report ([owner ruling](docs/api-decisions.md)); no house rule deletes it.

[Maintained developer tools](docs/maintained-developer-tools.md): only redundant code is deleted. Lack of production or CI callers does not make a developer tool redundant; add CI exercise. Keep every script listed with its purpose, runner role and CI check. Syntax and inventory gates enforce the baseline.

`AgentInstructionsTests` guards tracked-content portability. Stage additions/removals first; `.maintenance.json` and `.plan` are tracked.

[Aislop rules](docs/quality-gates.md): use installed `aislop`, never `npx aislop`. Run `aislop scan .` before completion and address findings; run `aislop scan --staged` before committing. Both scans are advisory. The Windows `aislop / quality-gate` job or its Windows preflight equivalent is authoritative (pin: `.aislop/fork-commit`).

[Instruction budgets](docs/quality-gates.md): keep this file strictly below 15000 characters and each blank-line-delimited block strictly below 3000. Preserve rules here and relocate narrative verbatim to linked docs. `AgentInstructionsTests` runs in both existing test jobs; locally run `dotnet test MFTLib.Tests/MFTLib.Tests.csproj -c Release -p:Platform=x64 --filter FullyQualifiedName~AgentInstructionsTests` and `wc -m AGENTS.md` (the file is pinned to LF). Build before a `--no-build` test run so its copied document is current.

## Architecture

[Components and ABI](docs/architecture.md): preserve native thread safety, runtime record geometry and validated compact ABI/stride before parsing. Copy native-backed strings into managed memory before freeing buffers. Preserve streaming/batched APIs and elevation dispatch. Direct local scans self-elevate; Watch stays unelevated and its broker elevates; Benchmark uses synthetic data. `MFTLibTestExtensions` ships separately, never inside MFTLib; its harness exposes production outcomes.

[Public surface](docs/architecture.md): `PublicSurfaceTests` pins every public type and member of MFTLib and MFTLibTestExtensions to `MFTLib.Tests/PublicSurface/*.approved.txt`; update it in the same pull request. Public members need a sample or reasoned consumer caller (`PublicMemberCallerTests`). Test-only access goes through `MFTLibTestExtensions`, which forwards to internal code. `InternalsVisibleTo` never names a consumer assembly. A pull request that grows an approved file names, in its body, the consumer production caller of every added member.

[API decisions](docs/api-decisions.md): owner rulings on the public surface, with reasons. Read it before proposing to remove, move or reshape a public member; "MFTLib never calls it" or "not an MFT primitive" does not reopen a ruling. Record each new ruling there in the same change.

[Index namespace boundary](docs/architecture.md): `MFTLib.Index` may use `MFTLib.NativeInterop` for the shared native boundary; dependencies on flat `MFTLib` remain restricted to `UsnJournalCursor`, `UsnJournalEntry`, `UsnJournalSettings`, and `UsnReason`. `NamespaceBoundaryTests` enforces the compiled-IL boundary with a mandatory negative control and verifies the shared namespace permission. Growing the allowlist requires review.

[Cache identity](docs/architecture.md) and [block format](docs/index-format.md): CacheTag compares exactly, including zero; initialize before completion. The library compares row-shaping options as the scan shape; the tag carries consumer meaning only. Preserve the documented mismatch, cache-only failure and diagnostic contracts.

[Checkpoint loss](docs/checkpoint-loss.md): classify journal observations, never exception wording. Preserve `JournalCheckpointLoss.DetectedDuring` labels and existing reports on unrelated faults; automatic recovery retains LiveWatch reports. An unresumable block's refused start retains the watch request; a successful rescan clears refusal and starts the watch. A failed rescan must never arm an unresumable cursor. Bounded catch-up recovery, refusal after three consecutive losses, and progress checks follow the linked contract.

[Query and writer lifetime](docs/query-lifetime.md): all seven row-scanning APIs borrow snapshots throughout scanning and observe cancellation before the first row and every 4096 rows; `FileIndexSet` borrows one member at a time and `Children` uses only caller cancellation. DisposeAsync cancels linked work and drains borrows before unmapping. Suspended enumerators retain borrows: dispose promptly. Preserve per-access IsReleased checks and BlockWriter scopes; BlockFile.Dispose drains existing scopes before unmapping.

[Watch lifetime](docs/watch-lifetime.md): each `FileIndex` coordinates one `RootKey` (`Status` is `RootStatus`); lifecycle verbs take a required `CancellationToken` and return `Task<RootOperationResult>`. Start readiness is connection plus StartWatch written, not CaughtUp. Waits follow the instance. Healthy watches survive rescan production until replacement commit; failed/cancelled production preserves them. Respect identity-checked publication, rescan recovery, fault consumption and stop-wins rules. Gates order lifecycle/write/state; no gate acquisition under state. Channel faults never recover. Manual restart failure reports RescanRestart, which stop returns once as Failed.

[Block ownership](docs/block-ownership.md): hold the owner lock before canonical validation, sweep, rename or deletion. Contention means cache-only InUse or private scanning. Never unlink `.lock` files; cache pruning leaves `*.mlix.lock` alone. `CacheDirectory.DeleteCached` is the lock-safe clearing API. Preserve its per-file outcomes and internal rejected-name callback contract. Only replacement publication changes cache location backing; reread `Status` after rescan, and preserve backing on failed/cancelled production.

[Broker lifetime](docs/broker-lifetime.md): one process/control pipe per session, one channel per volume operation; preserve request-id reservation and connection handshake. Root failure isolates its operation; control EOF ends all. Preserve the shared parse budget, block validation and ScanReady/catch-up classification. Heartbeat visits are five seconds; processing progress and client silence limits are 30 seconds. Heartbeats never reset processing progress; skip in-flight writes. Preserve --broker dispatch and bounded self-filtered diagnostics (`MFTLIB_BROKER_DIAG_INCLUDE_SELF=1` opts in).

### Native error messages

[Native error helper](docs/architecture.md): use `SetErrorMessage` in `MFTLibNative/internal.h` for native result `MftMessageChar errorMessage[256]` buffers (`wchar_t` on Windows, `char16_t` elsewhere). Windows truncation uses `_snwprintf_s(..., _TRUNCATE, ...)`; Debug asserts overflow. Avoid direct `swprintf_s` / `snprintf_s` calls at error-write sites.

## Naming

Full words in identifiers; `Mft` and `Usn` are NTFS names and stay.

## Roadmap

See `.plan` for details. Current release is **0.3.0** with USN journal support. Primary consumers are file-wizard and git-wizard.
