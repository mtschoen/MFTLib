# MFTLib

MFTLib is a .NET library for building file indexes, search tools, backup catalogs and
filesystem monitors. On a Windows NTFS volume it reads the Master File Table (MFT) directly
for a fast snapshot, then follows the USN change journal to keep that snapshot current
without walking the filesystem again. The same packed, memory-mapped index can also be
built from a saved MFT dump, or by walking a directory tree on any filesystem, including on
Linux. MFTLib's scans read file metadata, not file contents. The public API is managed C#;
volume I/O and record parsing run in a native C++ core.

## Platforms and requirements

- .NET 10 or later, in an x64 process.
- Windows x64 for live NTFS volumes. An in-process scan with `MftIndexSources.FromLocalVolumes`
  needs an elevated process. Live USN watching runs through `BrokerSession`, which keeps your
  application unelevated and performs volume access in one elevated child process.
- Windows or Linux x64, with no elevation, for saved MFT dumps (`MftIndexSources.FromMftDumpFile`)
  and for directory-walk indexing (`ProducerKind.Walk`).
- The Windows native library requires plain x64 (SSE2 baseline); AVX and AVX2 are not required.

Windows-only members carry `[SupportedOSPlatform("windows")]`. Target `net10.0-windows`, or guard
those calls with `OperatingSystem.IsWindows()` in a cross-platform project.

The package carries `runtimes/win-x64/native/MFTLibNative.dll` for Windows and
`runtimes/linux-x64/native/libMFTLibNative.so` for Linux. SDK-style .NET consumers
resolve the native library through the package's runtime assets. Builds and RID-less
publishes retain the runtime directories; RID-specific publishes place the selected
native library beside the application. The Linux library is built on Ubuntu 24.04
and requires glibc 2.33 and GLIBCXX_3.4.22.

## What the index reveals

An MFT scan reads the raw table, which applies no per-file access checks. The index holds the name,
parent folder, attributes, size and timestamps of every file on the volume, including files the
indexing account cannot open, such as other users' profiles and system folders. A scan reads no file
contents, but `FileIndex.ReadInlineContentAsync` reads small files' resident data from their MFT
records on request. The full table sits in the consuming process's memory, where anything able to read that
process can read it. Cached blocks live in the application's cache directory.
`CacheDirectory.EnsureCreated` restricts the directory itself to the current user and SYSTEM
(owner-only mode on Linux), but does not recursively repair existing files' permissions. Anything
running as that user can read the cache. MFT scans offer no subtree exclusion.
`DirectoryWalkOptions.PrunedDirectoryPaths` and the other directory-walk pruning rules skip
subtrees during a walk. Walk pruning is not a privacy boundary.

## Where an MFT scan and a directory walk differ

Both producers list each hard link in its directory. MFT rows for the same file share a `RecordKey`.
Use `SearchQuery.OneRowPerFile` to count or hash files once, and count a linked file once per folder
when computing folder sizes. Walk rows have a key per path.

A walk stores what the directory listing says. NTFS updates a listing lazily, so a walked
row can show an older size or write time than the file itself. `RootStatus.MftUnavailable` says
why a root was walked.

Name lookups follow one rule per platform, not the rule of each folder. On Windows, and in every MFT
index, `Find` ignores case. In a folder that Windows has marked case-sensitive (as WSL does),
`README.TXT` can therefore return `Readme.txt`; where both exist, the exact spelling wins. A walk on
Linux or macOS matches case exactly, also on mounted drives that ignore case.

## Install

```bash
dotnet add package MFTLib --version 0.3.0
dotnet add package MFTLib.TestExtensions --version 0.3.0
```

`MFTLib.TestExtensions` is a separate package for your test projects only. It provides an
in-process broker, scripted watches, synthetic cache blocks and synthetic journal records, so
tests exercise the production code paths without elevation or a real volume.

## Choose an integration model

| Scenario | Recommended API |
| --- | --- |
| Already elevated; scan once | `MftIndexSources.FromLocalVolumes` with `CacheMode.Disabled`, no watch |
| Saved MFT image on Windows or Linux | `MftIndexSources.FromMftDumpFile` as the only option set |
| Unelevated app, one UAC prompt, live changes | `BrokerSession.CreateIndexSource`, then `StartWatchingAsync` and `Changed` |
| Any directory tree on any filesystem | `RootKey.FromDirectory` (on NTFS the MFT serves it unless `WalkOnly`); a walk refreshes by rescanning |
| Query across several open indexes | `FileIndexSet` over one `FileIndex` per root |
| Warm start across runs | A persistent `CacheDirectory`; each cached block records its journal position |

## Quick start: query a live volume once

For a process already running elevated on Windows that needs a read-only snapshot, with no
broker, no watch and no cache directory:

```csharp
using MFTLib;
using MFTLib.Index;

var cancellationToken = CancellationToken.None;
RootKey root = new VolumeKey('C');
var options = new FileIndexOptions
{
    Root = root,
    CacheMode = CacheMode.Disabled,
    MftSource = MftIndexSources.FromLocalVolumes()
};

await using var index = await FileIndex.OpenAsync(options, cancellationToken);
var status = index.Status;
if (status.State != RootState.Ready)
{
    throw new InvalidOperationException(
        status.Failure is { } failure
            ? $"Root {status.Root} failed ({failure.Kind}): {failure.Message}"
            : $"Root {status.Root} is {status.State}.");
}

var query = new SearchQuery("*.log", NameMatchMode.Glob) { IsDirectory = false };
foreach (var entry in index.Enumerate(query, cancellationToken).Take(20))
{
    var observedSize = entry.IsSizeKnown ? $"{entry.Size} bytes" : "size unknown";
    Console.WriteLine($"{entry.Path} ({observedSize}, last write observed {entry.LastWriteTime:u})");
}
```

- `Producer` defaults to `ProducerSelection.Automatic`: the MFT when the volume allows it, otherwise a
  directory walk with the reason in `RootStatus.MftUnavailable`. `MftOnly` fails the root instead of walking.
- Check `RootStatus.State` before treating zero results as an empty root. An unelevated
  process settles the root `Failed` with `RootFailureKind.ProducerFailed` rather than throwing.
- Pass `null` as the name pattern to skip name matching. Set optional filters in the object initializer.
- Eligible MFT opens of one share key use one scan. Run as many queries as you like against it, and finish every
  enumeration inside the `await using` scope. Sizes and times are what the scan observed.
- Finish or stop every reader of the index's `FileEntry` values before the index is disposed. A property read
  still running on another thread at that moment can crash the process instead of throwing
  ([shutdown order](docs/query-lifetime.md)).

## Quick start: query a saved MFT dump

The dump source loads one saved `$MFT` file as a virtual volume, in process, on Windows or
Linux, with no elevation. You choose the drive letter; entries render paths under `dump:/D`.
The source supplies its own root and is never cached. Supply the source through
`MftSource`; `Root`, `CacheMode` and `CacheDirectory` must be null, and `CacheTag` must
be default. Other values throw `ArgumentException`.

```csharp
using MFTLib;
using MFTLib.Index;

var filePath = @"C:\dumps\volume.mft";
var cancellationToken = CancellationToken.None;
var options = new FileIndexOptions
{
    MftSource = MftIndexSources.FromMftDumpFile(filePath, 'D')
};

await using var index = await FileIndex.OpenAsync(options, cancellationToken);
var status = index.Status;
if (status.State != RootState.Ready)
{
    throw new InvalidOperationException(
        $"Dump scan failed ({status.Failure?.Kind}): {status.Failure?.Message}");
}

var query = new SearchQuery("Notes.txt", NameMatchMode.Exact);
foreach (var entry in index.Enumerate(query, cancellationToken))
{
    var observedSize = entry.IsSizeKnown ? entry.Size.ToString() : "?";
    Console.WriteLine($"{entry.Path}  {observedSize}");
}
```

A dump is untrusted input. A missing, empty or malformed file settles the volume `Failed`
with the reason in `RootStatus.Failure.Message`. A dump is an MFT image, so small files' resident data is in it, but
`FileEntry.Open` and `OpenStream` throw `InvalidOperationException` for its entries.

## Quick start: watch a volume through the broker

An unelevated application dispatches broker mode first, then owns one `BrokerSession`. The
session launches its elevated child on first use, so the UAC prompt appears when the first
scan needs it.

```csharp
using MFTLib;
using MFTLib.Index;

if (ElevatedEntryPoint.RunBrokerIfRequested(Environment.GetCommandLineArgs()))
{
    return;
}

var cancellationToken = CancellationToken.None;
var cacheDirectory = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyApp", "index-cache");

await using var session = new BrokerSession();
var options = new FileIndexOptions
{
    Root = new VolumeKey('C'),
    CacheDirectory = cacheDirectory,
    MftSource = session.CreateIndexSource()
};

await using var index = await FileIndex.OpenAsync(options, cancellationToken);
index.Changed += change => Console.WriteLine($"{change.Kind}: {change.Path ?? change.Name}");
index.WatchChanged += change =>
{
    Console.WriteLine($"Root {change.Root}: {change.Watch.State}");
    if (change.Fault is { } fault)
    {
        Console.Error.WriteLine($"{fault.Kind}: {fault.Exception.Message}, automatic recovery: {fault.IsRecovering}");
    }
};

var startResult = await index.StartWatchingAsync(cancellationToken);
if (startResult.Outcome == RootOperationOutcome.Failed)
{
    Console.Error.WriteLine($"Root {startResult.Root} did not start: {startResult.Exception}");
}

await index.WaitForCatchUpAsync(cancellationToken);
Console.WriteLine("Watching. Press Enter to stop.");
Console.ReadLine();
```

- Run the compiled executable, not `dotnet MyApp.dll`: the session relaunches the current
  executable elevated, and that process must reach the dispatch call first.
- `CacheMode.Persistent`, the default, and `CacheMode.ExistingOnly` require a nonblank,
  application-owned `CacheDirectory`; without one, `OpenAsync` throws `ArgumentException`.
  `Persistent` warm-starts from cached blocks and scans what is missing, `ExistingOnly` opens
  only from the cache and never scans, and `Disabled` uses private blocks deleted on close.
  The library compares the options that shape rows (`DirectoryWalk` and
  `MftScanOptions.IncludeFreed`) itself as the block's scan shape; change the version of
  `FileIndexOptions.CacheTag` only when your own meaning of the cached rows changes.
- A journal event carries no size or last-write time, so an event can make a scanned
  observation unknown until a rescan observes it again. Content changes (overwrite, extend,
  truncate) invalidate both; a basic-information change invalidates only the last-write time;
  rename, move and other reasons keep both. Check `IsSizeKnown` and `IsLastWriteTimeKnown`
  independently. On `IndexRow` and `FileEntry`, `LastObservedSize` is the last length in bytes
  or `null` if none was observed. When `IsSizeKnown` is false, a non-null length (even zero)
  is an estimate. `Size` then returns zero and size filters exclude the row. A cache-only
  report can use the estimate without opening the file. Rescan to seed missing observations.
- Catch-up reaches a journal position, not an atomic metadata snapshot: a file
  held open by a writer can change size and time with no further journal record until close
  (so a watched row and a fresh scan can each hold a different known size or time), and a
  watched directory's `LastWriteTime` is the last observation of the directory's own record
  and does not move when a child is created, renamed or deleted without a journal record for
  the parent. Take a fresh observation (such as a stat) or rescan after writers close where
  current metadata is required.
- When `BrokerSession.Ended` completes, the elevated process is gone. Dispose the indexes
  built over that session, then the session, and create new ones.

## Shared volume views

Eligible MFT indexes with the same source instance, volume, serial, cache directory and CacheTag share one scan,
mapping, owner lock and journal watch. Each index keeps its own root, query scope, borrows and disposal. Adding a
directory view while watching attaches without another scan. Its Changed event reports changes whose current or
previous path lies inside that view; a move across two views reaches both as Renamed, while a held-handle delete into `$Extend\$Deleted` keeps its pre-move path and reports `DeletePending` followed by `Deleted` when the last handle closes. Rescans coalesce per scan,
and block generation and checkpoint facts are shared. Walks and dumps own private scans.

## Failure channels

- **`RootStatus.Failure`** reports why opening or scanning a root failed: `CacheDeclined`,
  `CacheIdentityMismatch`, `InUse`, `CacheDirectoryUnusable`, `ProducerFailed` or `MftUnavailable`. A failed root accepts
  `RescanAsync`, except that `MftUnavailable` with `NoMftSource` stays failed while `FileIndexOptions.MftSource` is null.
- **`RootOperationResult.Exception`** carries the exception of a `Failed` result from the four lifecycle verbs on `FileIndex` and from `ReadInlineContentAsync`.
  `StopWatchingAsync` returns an outstanding watch fault once as a `Failed` result.
- **`FileIndex.WatchChanged`** reports every change of `RootStatus.Watch.State`, including recovery and its
  return to `CaughtUp`, and every live watch fault, in one event with a per-root version.
  `WatchFault.IsRecovering` says whether automatic recovery accompanies that fault.
- **Exceptions** are for caller errors: invalid options, duplicate roots in `FileIndexSet`,
  a lifecycle call from inside an index event handler, cancellation and use after disposal.
  An unusable `CacheDirectory` is not one: `OpenAsync` scans privately, or with `ExistingOnly`
  reports `CacheDirectoryUnusable` ([block ownership](docs/block-ownership.md#preparing-the-cache-directory)).
  A string too long to be made into a path is an invalid option.
  `CacheDirectory.EnsureCreated`, called directly, throws what creating or securing the directory raised.

## Samples

`SampleProgram.Direct` runs one-shot queries over a live volume or a saved dump: `search`,
`tree`, `children`, `open`, `content`, `largest`, `duplicate-names` and `scan`. `SampleProgram.Watch` uses the broker:
`scan`, `watch`, `rescan`, `journal`, `cache` and `elevation-status`. With no arguments
it watches every ready local NTFS volume until Enter. During an attended watch, type `add-root C:\Windows` to attach
another root. An empty line or end of input stops; `--seconds N` keeps a timed run free of input reads.

```powershell
.\SampleProgram.Direct\bin\x64\Release\net10.0\SampleProgram.Direct.exe search C --name notes
.\SampleProgram.Watch\bin\x64\Release\net10.0\SampleProgram.Watch.exe watch C
.\SampleProgram.Watch\bin\x64\Release\net10.0\SampleProgram.Watch.exe scan C:\Projects --producer walk --prune-name node_modules
```

`scan`, `watch` and `rescan` take `--prune-name NAME`, repeatable, which sets
`DirectoryWalkOptions.PrunedDirectoryNames`: a walked root records a directory with that name but not what is
beneath it. MFT scans ignore it, so on NTFS use `scan` or `rescan` with `--producer walk`.

Run the compiled executables so they can request elevation. Set `MFTLIB_SAMPLE_UNATTENDED=1`
to suppress the elevation dialog and UAC prompt. If the command requires elevation and the
process is not elevated, it reports that elevation was skipped and exits 1. `--producer walk` is accepted by the
Watch sample's `scan` and `rescan` only, and needs no elevation; `watch` and `journal` refuse it because a walked
root has no live watch and no USN journal.

## Where to go next

- [Broker integration guide](https://github.com/mtschoen/MFTLib/blob/main/docs/broker-integration.md): session ownership, cached opens, watches, faults and journal growth.
- [Broker scan sizing](https://github.com/mtschoen/MFTLib/blob/main/docs/broker-scan-tuning.md): block capacity, concurrent parse threads and catch-up tuning.
- [Testing your integration](https://github.com/mtschoen/MFTLib/blob/main/docs/broker-testing.md): the `MFTLib.TestExtensions` harness, scripted watches and synthetic blocks.
- [Checkpoint loss](https://github.com/mtschoen/MFTLib/blob/main/docs/checkpoint-loss.md): why a volume rescanned instead of resuming, and what journal size would have helped.
- [Watch lifetime](https://github.com/mtschoen/MFTLib/blob/main/docs/watch-lifetime.md): start, stop, rescan, recovery and event ordering.
- [Query lifetime](https://github.com/mtschoen/MFTLib/blob/main/docs/query-lifetime.md): snapshot borrows, row views, entry handles and paths.
- [Block format](https://github.com/mtschoen/MFTLib/blob/main/docs/index-format.md): cache files, cache identity, freed records and row columns.
- [Block ownership](https://github.com/mtschoen/MFTLib/blob/main/docs/block-ownership.md): cache directory protection, owner locks and safe cache deletion.
- [Broker lifetime](https://github.com/mtschoen/MFTLib/blob/main/docs/broker-lifetime.md): pipes, heartbeats, stall limits and diagnostics configuration.
- [Elevation](https://github.com/mtschoen/MFTLib/blob/main/docs/elevation.md): attended and unattended sample runs.
- [Linux package](https://github.com/mtschoen/MFTLib/blob/main/docs/linux-package.md): which native library ships and how it is checked.
- [API decisions](https://github.com/mtschoen/MFTLib/blob/main/docs/api-decisions.md): the reasons behind the public surface.

## Building from source

On Windows:

- Install Visual Studio 2022 with the Desktop development with C++ workload, Windows SDK
  10.0.28000 (the native project pins it), and .NET SDK 10.0.402 or a later 10.0.4xx patch (`global.json`).
- Run `.\init.ps1 -Build`, or `.\scripts\build-windows.ps1` to build without checkout
  initialization. The default is Release|x64; pass `-Configuration Debug` for Debug|x64.
- Run `.\scripts\run-tests.ps1` for the pull request test selection, or
  `.\scripts\run-coverage.ps1 -NonInteractive` for every test with coverage, as the nightly run does. See
  [coverage procedures](https://github.com/mtschoen/MFTLib/blob/main/docs/development-coverage.md).

On Linux:

- Install .NET SDK 10.0.402 or a later 10.0.4xx patch (`global.json`), cmake, ninja and g++.
- Run `./init.sh --build` to build the native library and the managed projects.
- Run `bash scripts/run-tests-linux.sh` for the pull request test selection, or
  `bash scripts/coverage-linux.sh` for every test with coverage, as the nightly run does.

The [architecture contracts](https://github.com/mtschoen/MFTLib/blob/main/docs/architecture.md)
describe the components and the source layout.
Maintainers follow the [0.3.0 release runbook](https://github.com/mtschoen/MFTLib/blob/main/docs/handoff-release-0.3.0.md)
for release validation, publication and consumer bridge retirement.

## License

[MIT](https://github.com/mtschoen/MFTLib/blob/main/LICENSE.txt)
