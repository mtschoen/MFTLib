# Linux native library in the package

The `MFTLib` package carries `runtimes/linux-x64/native/libMFTLibNative.so` next to the Windows
`runtimes/win-x64/native/MFTLibNative.dll`. SDK-style .NET consumers resolve both libraries
through the package's runtime assets. Ordinary builds and RID-less publishes retain the
runtime directories; RID-specific publishes place the selected native library beside the
application.

## Which library ships

The Release library built by `scripts/build-linux.sh`, never the coverage build in
`build/linux-coverage`. It is built on Ubuntu 24.04 (glibc 2.39, gcc 13) as that image ships it:
no older build container, no static libstdc++. `scripts/check-linux-native.sh <library>` is the
acceptance check. It fails unless the library is a 64-bit x86-64 ELF shared object, shows no
`__gcov` symbol in `nm -D`, carries no RPATH or RUNPATH, and exports every cross-platform
`MFTLibNative` entry point declared in the managed interop sources. The Windows-only imports
live in `MFTLibNative.UsnJournal.cs`. The check prints the highest `GLIBC_` and `GLIBCXX_` symbol
version the library imports (`objdump -T`); those printed values are the floor the package README
states. The current floors are glibc 2.33 and GLIBCXX_3.4.22, as this check prints them. Update the README
sentence when the check prints different values.

## How a release gets the library

A Windows release builds the linux-x64 library in WSL. CI's `linux-native-<sha>` artifact is listed by the
Gitea artifacts API (`GET /actions/runs/{id}/artifacts`), but the release does not download it:

- `scripts/build-linux-native.ps1` builds the Release library in WSL (`wsl -d Ubuntu-24.04`, the
  same Ubuntu 24.04 floor) through `scripts/build-linux.sh`, runs `scripts/check-linux-native.sh`
  and returns the Windows path of the library. It deletes any previous library first.
- `scripts/release.ps1` calls it and passes the path to the
  pack as `-p:MFTLibLinuxNativeLibrary=<path>`. `MFTLib.csproj` packs the property's file at the
  `runtimes/linux-x64/native` entry. A plain `dotnet pack` without the property makes a package
  that `scripts/Test-ReleasePackages.ps1` rejects, because it requires that entry.
- `scripts/build-linux.sh` points managed Smoke restore and build paths at a temporary
  `MFTLibSmokeArtifactsDirectory` (see `Directory.Build.props`), so the WSL stage leaves the
  Windows checkout's `obj` and `bin` alone.
- `release.ps1` requires a clean tree at the release commit, so the library is built from `HEAD`.

## Release validation and publication

Before either a dry run returns successfully or publication starts,
`scripts/Test-ReleasePackages.ps1` requires a single `lib/net10.0/MFTLib.dll` entry and
`lib/net10.0/MFTLib.xml` in MFTLib, and `lib/net10.0/MFTLibTestExtensions.xml`
alongside the test-extension assembly in MFTLib.TestExtensions. It copies `lib/net10.0/MFTLib.dll` into a seekable stream and runs `scripts/QueryInstrumentationMetadata.cs` (`PEReader`/`MetadataReader`), rejecting unreadable PE metadata, wrong assembly identity, missing expected owner types, or any leaked query test counter, observer field, or non-shipping signature ([quality gates](quality-gates.md#query-test-instrumentation-gate)). Validation also checks package identities, matching versions, the exact MFTLib dependency,
native libraries, README, and license. Each symbol package must be a readable
ZIP containing its expected entry: `lib/net10.0/MFTLib.pdb` in MFTLib and
`lib/net10.0/MFTLibTestExtensions.pdb` in MFTLib.TestExtensions. Missing files,
directories, empty files, non-ZIP files, and ZIPs without the expected PDB
entry fail validation before a dry run succeeds or publication begins.

For both dry-run and publish mode, set `MFTLIB_GITEA_REPOSITORY_URL` in the
release environment to the canonical repository's literal HTTPS or SSH URL.
Missing input and remote aliases are rejected before the pipeline starts.
Both the canonical ancestry check and its tag push use that same value;
local remote names and push URLs are not consulted. GitHub remains the public
SourceLink mirror.

In publish mode, the script publishes the NuGet packages, then pushes the tag
to Gitea and GitHub in that order. Either tag-push failure exits with status 1.
GitHub release creation runs only after both pushes succeed. A failure at this
stage does not undo already published NuGet packages or a successful Gitea push.

Run the offline regressions with:

    pwsh -NoProfile -File scripts/test-release-package-validation.ps1
    pwsh -NoProfile -File scripts/test-release-notes.ps1

The first compiles minimal valid managed fixture assemblies, checks missing, duplicate, unreadable, wrong-identity and missing-owner `lib/net10.0/MFTLib.dll` entries plus missing, malformed and PDB-less symbol archives for both packages, and builds `MFTLib/MFTLib.csproj` once with `-p:QueryTestInstrumentation=true` under Core MSBuild into a temporary artifacts directory to prove `Assert-ReleasePackages` rejects the real instrumented `MFTLib.dll`. The second tests canonical-destination validation and release-note handling
and runs the production GitHub-push tail in isolated PowerShell processes with
fake Git and GitHub CLI commands.

Windows validation inspects the DLL extracted from the package with dumpbin for
redistributable imports and VEX/EVEX instructions. Instruction attribution requires
the matching native build PDB to remain discoverable by dumpbin. Missing symbols,
failed disassembly, empty output, and unknown advanced-instruction owners fail
validation. Only the checker's exact reviewed CPU-dispatched runtime symbols are
permitted. These symbols are validation inputs; applications need no PDB to run.
The symbol-assisted check is backed by a real AVX2 negative rebuild rather than
treated as a complete reachability proof. A compiler/runtime update can require
review of an exact runtime symbol against that toolset's dispatch implementation.

After building Release/x64, run the real native regression with:

    pwsh -NoProfile -File scripts/test-release-package-validation.ps1 -NativeIntegration

The regression validates the packaged default DLL, then rebuilds it in a temporary directory,
moves the matching PDB elsewhere and packages the DLL without the PDB. Windows runtime validation
rejects that archive without the symbols and accepts the same archive when given the PDB via `-SymbolPath`.
Finally, it builds and packages an AVX2 variant and verifies that validation rejects it for an
instruction violation without executing the DLL.

## CI

The `linux-package` job of `.gitea/workflows/test.yml` runs on pull requests, pushes to `main`
and `pr-crew/merge-train/**` branches, and the nightly schedule unless `NIGHTLY_CI` is off.
On pull requests, the build, library check, package smoke and upload run only when the
[`linux-package-build` path scope](quality-gates.md#path-scopes) is selected and the
docs-only/pin-only build filter does not skip them. Local `--changed-from` preflight uses
the same two filters for its build, library check and package smoke.

Before building, the Linux package job runs
`bash scripts/check-linux-native.tests.sh`. This offline self-test replaces
readelf, nm and objdump output to exercise architecture, export, instrumentation,
search-path and version-ordering checks without elevation or a native build.
On pull requests the `linux-package-tests` [path scope](quality-gates.md#path-scopes)
selects it (a change to either script, or any fail-open case). It runs first in the local
linux-package preflight scope. The subsequent real-library check remains the
integration evidence for the package artifact.

When the build is selected, the job runs `scripts/build-linux.sh`, which builds the Release library (or reuses the library restored from the native build cache) and runs the managed Smoke tier of [SMOKE.md](../SMOKE.md) against it, then runs `scripts/check-linux-native.sh`,
and runs `scripts/smoke-package-linux.sh`. That script packs MFTLib on Linux with the library under
the version `0.0.0-package-smoke` (never published), restores in locked mode only from a local feed
with an empty package cache into a temporary copy of `scripts/package-smoke`, and runs that console
project without an implicit restore. The script updates only the copied lock file's `MFTLib` content
hash to match the package it just packed, leaving the checkout's lock file unchanged. The project links the
test dump builder `MFTLib.Tests/TestSupport/MftDumpFixture.cs`, loads a dump through
`MftIndexSources.FromMftDumpFile`, asserts `dump:/D/documents/Notes.txt` is indexed with 11 bytes,
and asserts the library came from `runtimes/linux-x64/native` of the output and was not copied flat.
When packaging runs, the job uploads the library and check output as `linux-native-<commit SHA>`.
A [main push that reuses a verified merge-train result](quality-gates.md#main-push-reuse-of-a-merge-train-result)
does not upload a new artifact. Look for `linux-native-<merge-train commit SHA>` on the evidence
run named in the detector log.

## Windows package smoke

Run `pwsh -NoProfile -File scripts/build-windows.ps1`, then
`pwsh -NoProfile -File scripts/smoke-package-windows.ps1`. The smoke packs the existing
Release/x64 build into a private feed under version `0.0.0-package-smoke`, restores a
plain .NET 10 PackageReference consumer into an empty package cache, and runs both its
build output and its RID-less publish output. The consumer sources and linked dump
fixture are staged outside the checkout, with ancestor Directory.Build imports disabled,
so repository source-build copy targets cannot supply its native DLL.

Both runs require `runtimes/win-x64/native/MFTLibNative.dll`, reject a flat native DLL,
index the synthetic 11-byte Notes.txt entry, and check the loaded Windows module path.
The package must contain neither custom MFTLib build-target entry. RID-specific publish
is not subject to the no-flat assertion because the SDK flattens its selected native asset.

`scripts/release.ps1` (`-DryRun` and `-Publish`) also invokes the smoke with `-PackagePath` on the
exact full release package it packed, before the dry run returns or anything publishes. The Windows CI job runs the standalone smoke after
coverage has built Release/x64; the local `windows` preflight scope runs it at the same point.
The smoke also validates the selected package's Windows imports and plain-x64
instruction baseline, then runs the real AVX2 negative-control regression.
