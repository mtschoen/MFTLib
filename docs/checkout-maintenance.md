# Checkout maintenance

## Cleaning the working tree

`git clean -ffxd` must always be safe to run. It is the check that this checkout still matches a fresh clone, so it is run before starting new work, and it must never be the thing that loses something.

That safety comes from an invariant, not from a wrapper: **nothing unrecoverable lives in the working tree.** Every file here is either tracked and pushed, or reproducible by re-running a tool. There is no exclude list, because an exclude list would leave the tree unequal to a fresh clone and defeat the reason for cleaning.

Anything that fails that test belongs somewhere else. If a file is worth keeping, track it and push it; if it is only worth keeping on one machine, keep it outside the working tree. Do not add a file to this repository that is neither.

`.maintenance.json` is tracked maintenance state: it records which findings were actioned and which were deliberately rejected, and nothing regenerates that history. The backlog in `.plan` also remains tracked.

Git offers no way to protect a file from `git clean`. Aliases cannot shadow built-in commands, there is no `pre-clean` hook, and `-x` overrides `.git/info/exclude`. Only tracked files and files outside the tree are safe, which is why the invariant above is the whole mechanism.

What a clean removes and how each comes back:

| Removed | Restored by |
| --- | --- |
| `bin/`, `obj/`, `x64/`, `build/`, `.vs/`, `node_modules/`, `TestResults/` | rebuild |
| Coverage reports and logs at the repository root | re-run the coverage scripts |
| `.claude/` and `.aislop/` scan output and caches | re-run aislop or inspectcode |
| `.claude/settings.local.json` | re-granted as needed; broad grants live in the user-scope settings |
| `.claude/AISLOP.md`, `.claude/CLAUDE.md` | `aislop hook install claude --project` |

`.claude/AISLOP.md` and `.claude/CLAUDE.md` are generated boilerplate the aislop installer writes into a sentinel-fenced block, which is why they are not tracked. They do not restore themselves - nothing rewrites them until that command is run, so run it after a clean. It is also how to refresh them after an aislop upgrade.

`.aislop/` run history (`history.jsonl`) and session logs are ephemeral runtime telemetry. The quality gate enforces an absolute `failBelow: 100` threshold on the current tree rather than relative historical deltas, so past run logs are not required to build or verify the repository, and fresh scan output and caches are regenerated on the next run.

### Getting back to work after a clean

`init.ps1` (Windows) and `init.sh` (Linux) at the repository root do the two things a clean does not undo by itself - the NuGet restore and the generated agent files - and report any prerequisite they cannot install for you:

```powershell
git clean -ffxd && .\init.ps1          # restore and agent files
git clean -ffxd && .\init.ps1 -Build   # also build the solution Release|x64
```

From `cmd.exe`, use `init.bat`, which forwards to the same script:

```bat
git clean -ffxd && .\init.bat
git clean -ffxd && .\init.bat -Build
```

Keep the `.\` prefix. On systems with `NoDefaultCurrentDirectoryInExePath=1`, `cmd.exe` does not search the working directory for executables and a bare `init.bat` fails with "not recognized as an internal or external command".

```bash
git clean -ffxd && ./init.sh           # restore only
git clean -ffxd && ./init.sh --build   # also build native (cmake/ninja) + managed and run the Smoke tier
```

The solution and project configuration lists contain only x64. Linux
`./init.sh --build` builds the native Release library with CMake/Ninja, runs the
managed Smoke tier through `scripts/build-linux.sh` (a failing Smoke test fails
init), and builds the managed projects with `-c Release -p:Platform=x64`. Managed outputs are under
each project's `bin/x64/Release/net10.0` directory. After initialization, run
`bash scripts/test-agent-instructions.sh` from the repository root to build
and run the instruction checks with the same configuration and platform.

Both are idempotent, so they are safe to run at any time, not only after a clean.

### macOS

macOS is supported for tests and development only. The `MFTLib` package ships no macOS native library. CI runs the
suite on macOS only in the opt-in [nightly macOS tests](quality-gates.md#nightly-macos-tests). With cmake, ninja, the Xcode command line tools and the .NET 10 SDK on `PATH`:

```bash
bash scripts/run-tests-macos.sh              # native build, then every test but DumpFile
bash scripts/run-tests-macos.sh --dump-file  # native build, then only the DumpFile tests
```

The script builds `build/macos/libMFTLibNative.dylib` and writes `TestResults/macos/tests.trx` or `dump-file.trx`. It takes
the `--selection`, `--coverage` and `--native-output-supplied` flags of `scripts/run-tests-linux.sh`, so
`scripts/run-tests-core.sh` runs the core selection through it.
Live NTFS volumes, the USN journal and elevation are Windows-only. Benchmark memory measurement
supports Windows and Linux only, and its tests are conditioned accordingly. On a machine that is not x64,
`Directory.Build.props` compiles managed code as AnyCPU so the native .NET runtime can load it; `-p:Platform=x64` still names the output path.

`init.sh --build` and native coverage are not supported on macOS.

### Worktree-only mode (pr-crew review worktrees)

`.\init.ps1 -WorktreeOnly -Build` and `./init.sh --worktree-only --build` prepare a bare review worktree: NuGet restore and, with the build flag, the same native and managed Release|x64 build as normal mode (on Linux including the managed Smoke tier), and nothing else. Worktree-only mode writes no git configuration, runs no `git` command, installs no agent instruction files (`aislop hook install`), so it touches nothing outside the worktree beyond package-manager caches. A missing prerequisite (the dotnet SDK; with build, also amd64 MSBuild with the MSVC workload on Windows, or cmake, ninja and g++ on Linux) exits non-zero with one line naming it, and nothing prompts. Without the build flag it restores only. `init.bat` forwards `-WorktreeOnly` like any other argument.

The repository root `.pr-crew.toml` declares both commands under `[review.setup]`, so pr-crew runs them in each review worktree and reports whether the worktree was built. Both platforms are declared because both build the native library the tests load (MFTLibNative.dll with MSVC on Windows, libMFTLibNative.so with cmake and Ninja on Linux). The init regressions below assert the mode's no-git contract.

Windows `init.ps1 -Build` calls `scripts/build-windows.ps1 -Configuration Release -NoRestore` after its successful NuGet restore. The shared build serves managed coverage, native coverage and the aislop workflow: it builds the native x64 DLL with v143 and an absolute trailing-backslash `SolutionDir`, then builds `MFTLib.Tests`, whose project references build the other six managed projects. `scripts/windows-tools.ps1` owns checked Visual Studio discovery for build, init, native coverage and release, selecting amd64 MSBuild through `vswhere` with BuildTools included. Init collects discovery errors in its missing-prerequisite summary and continues checking the remaining prerequisites. Run `./scripts/build-windows.ps1` for a standalone Release restore/build, or pass `-Configuration Debug`. Use `-NoRestore` only after a successful restore. Release checks Clean before coverage; coverage's shared build owns its restore. Linux continues to use cmake/Ninja through `scripts/build-linux.sh` and restores managed projects individually because dotnet cannot load the native `.vcxproj`.

Native output distribution belongs to the managed build. On Windows,
`Directory.Build.targets` copies `MFTLibNative.dll` and its available PDB from
root `x64/<Configuration>` to each managed project's output after its build;
build native before managed when using dotnet. Visual Studio MSBuild orders
native builds through the managed projects' `ProjectReference` entries. On
non-Windows hosts, `MFTLibNative.Linux.props`, explicitly imported by MFTLib and
MFTLib.Tests, copies one library with `Always`, so a flavor switch overwrites the output library whatever the file timestamps, chosen by `MFTLibNativeLinuxFlavor`: `Release` is
`build/linux/libMFTLibNative.so` (`scripts/build-linux.sh` passes it) and `Coverage` is
`build/linux-coverage/libMFTLibNative.so` (`scripts/coverage-linux.sh` passes it). The unselected library is
never included. On macOS the only flavor is `Release`: `build/macos/libMFTLibNative.dylib`
(`scripts/run-tests-macos.sh` builds it). An unset flavor, as in a plain `dotnet build`, means Coverage when that library exists,
otherwise Release.
Referencing managed projects receive that item through the SDK. With neither
source present, managed-only builds remain available. Package runtime assets
follow the separate [Linux package contract](linux-package.md).

CI verification: the `windows` job in `.gitea/workflows/test.yml` runs `scripts/ci-post-clean-destructive.ps1` (the clean, both init entry points, the idempotency rerun and `init.ps1 -Build` with a clean-tree assertion after each), but only on the push to `main` (see [quality gates](quality-gates.md)). A pull request does not run it, so run the disposable acceptance check below when a change touches init, build or ignore files.

The Linux CI job also runs `./init.sh --build` before coverage. It starts
without the Release/x64 test assembly, verifies init creates that assembly,
and then runs `AgentInstructionsTests` with `--no-build`. The separate `docs`
job runs `scripts/test-agent-instructions.sh`.

### Init regression checks

On Linux, `bash scripts/init.tests.sh` runs a temporary copy of `init.sh` and `scripts/build-linux.sh` against command
doubles that log every invocation. It asserts, for worktree-only mode (without and with `--build`, a restore failure and
a missing dotnet SDK) and for normal mode (the agent-file install, a restore failure, a native build failure and a
full build), which commands run, in which order and with which exit code, including that the managed Smoke tier runs
after the native build with the Release native library selected. The Linux CI job runs it when the `init` [path
rules](quality-gates.md#path-scopes) select it; workflow edits and globally unclassified paths select all scopes,
including `init`.

On Windows, `init.ps1` is functions plus a thin entry point that runs only when the script is executed, never when it is
dot-sourced. `scripts/init.tests.ps1` dot-sources it and tests the branch logic in one PowerShell process with
Pester 6 mocks for `dotnet`, `aislop`, `git` and the helper functions that reach the machine, plus a temporary
`build-windows.ps1` that can throw or return a nonzero exit code. The worktree-only success and restore-failure cases invoke a
temporary copy of `init.ps1` in that same process to check switch binding, the commands dispatched and the caller-visible exit code. The tests cover
every `exit` path (`Invoke-Init` sets the status by reference and the entry point exits once), `-WorktreeOnly` with and without
`-Build`, restore, hook-install and build failure, and the `settings.json` line-ending normalization. Its last
Describe launches real child shells for what only a real launch proves: `init.bat` preferring `pwsh`, forwarding both
flags exactly and propagating the exit code, `init.bat` falling back to Windows PowerShell without inventing `-Build`, and
restore output reaching the caller before `Done.` under `PSNativeCommandUseErrorActionPreference`. Run it with
`pwsh -NoProfile -File scripts/test-init-pester.ps1`. On pull requests the Windows job runs it only when the
[path rules](quality-gates.md#path-scopes) select the `init-pester` scope: a change to `init.ps1`, `init.bat`,
`scripts/init.tests.ps1`, `scripts/test-init-pester.ps1` or `scripts/windows-tools.ps1`, a workflow edit, or a globally
unclassified path. A managed-only pull request skips the step even though its build steps run. Main pushes,
merge-train pushes and nightly runs always run it.

Local CI preflight runs the Linux check as the `init-linux` gate and the Pester check as the `init-pester` gate
(Windows only); the other platform is reported as unavailable.

For real-build acceptance, commit the change locally, provision the documented dependencies beforehand, clone the
repository to a disposable directory, run `git clean -ffxd` there, then run the platform entry point with and without
the build flag and confirm `git status --porcelain` is empty. The Windows main-push-only post-clean verification
checks the original CI checkout the same way.

Prerequisites checked but not installed - Windows: .NET SDK, Visual Studio with the MSVC C++ workload, aislop, reportgenerator (managed coverage summaries and HTML reports), Pester 6 (the in-process init tests; a runner without it is fixed at the service, never by a workflow step). Linux: .NET SDK, cmake, ninja, g++, aislop, gcovr (native coverage only).
