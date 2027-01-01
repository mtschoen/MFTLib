# Changelog

## 0.3.0

MFTLib 0.3.0 replaces the 0.2 record arrays with one file index. `FileIndex` builds a packed,
memory-mapped index per volume from a live volume through the elevated broker, an in-process scan
of a live volume, a saved MFT dump, or a directory walk. It keeps MFT-backed volumes current from
the USN journal and caches blocks between runs. The MFT scanner, journal reader and native parser
are internal; applications reach them through `FileIndex`, `MftIndexSources` and `BrokerSession`.
Test support ships as the separate `MFTLib.TestExtensions` package.

### Added

- Watch events and faults name their source by root: `WatchChange.Root` and `WatchFault.Root` are the `RootKey` of the index that raises them, so views sharing one volume watch each receive their own root. `RootStatus.Volume` names the volume under it.
- `FileEntry.Open(FileAccess access, FileOptions options = FileOptions.None, bool preserveLastAccess = false)` returns a `SafeFileHandle` on an entry's file or directory, by NTFS file id for an MFT entry and by path for a walked entry. Linux and macOS open a directory for reading only.
- `Open` and `OpenStream` on a symbolic link to a file open the link itself and never its target: on Windows the stream is empty, and on Linux and macOS both throw `IOException`.
- `FileEntry.OpenStream`, with the same parameters, returns a `FileStream` over an entry's file. A directory entry, and a walked entry whose path is now a directory, throws `EntryIsDirectoryException`, derived from `IOException`.
- Both with `preserveLastAccess: true` read without moving the NTFS last-access time, by id and by path, and open plainly when the file refuses the marker.
- Both throw the same exception types for MFT and walked entries: `UnauthorizedAccessException` for access denied, `FileNotFoundException` for a file or parent directory that is gone (a deleted record another handle still holds included), `IOException` with its HRESULT for every other operating system failure, and `ArgumentOutOfRangeException` for an `options` bit that is neither a `FileOptions` value nor `FileEntry.NoBuffering`.
- An unusable `FileIndexOptions.CacheDirectory` does not fail `OpenAsync`: a `Persistent` open scans into a private block and an `ExistingOnly` open reports `RootFailureKind.CacheDirectoryUnusable` with the reason.
- Same-key MFT views share one volume scan, mapped block, cache owner lock, journal watch and recovery. Each view keeps its own root, query borrows, disposal, anchors and watch request. Concurrent rescans coalesce into one running and at most one pending production.
- The Watch sample accepts `add-root <path>` while watching; Enter or end of input stops the attended command loop.
- The Watch sample's `scan`, `watch` and `rescan` take a repeatable `--prune-name NAME`, which sets `DirectoryWalkOptions.PrunedDirectoryNames` on walked roots. Its `--producer walk` needs no elevation and is accepted by `scan` and `rescan` only, because a walked root has no live watch and no USN journal.
- `FileIndex` in `MFTLib.Index` holds one root: `OpenAsync`, `Status` for that root, and the queries `Search`, `Enumerate`, `EnumerateRows`, `Find` and `RootEntry`.
- `FileIndexSet` answers `Search`, `SearchExactNames`, `Enumerate`, `EnumerateRows` and `Find` across several indexes, so an application that holds a volume, a walked folder and a dump together queries them as one.
- Hard links in queries: `FileEntry.HasOtherLinks`, `IndexRow.HasOtherLinks` and `IndexRow.RecordKey` (the file's key, the same for every link of a file) tell which rows share a file, and `SearchQuery.OneRowPerFile` returns one matching row per file.
- `FileEntry` handles with `Name`, `Path`, `Size`, `LastWriteTime`, `Attributes`, `Parent`, `Children()`, `Open` and `OpenStream`, with `IsSizeKnown` and `IsLastWriteTimeKnown` for values a scan could not observe.
- `SearchQuery`: exact, substring and glob name matching, case sensitivity, subtree, file or directory, size and last-write bounds, and deleted rows.
- `EnumerateRows` yields non-allocating `IndexRow` views for whole-root passes.
- Index sources: `BrokerSession.CreateIndexSource`, `MftIndexSources.FromLocalVolumes` for an elevated process, and `MftIndexSources.FromMftDumpFile` for a saved `$MFT` file on Windows or Linux without elevation.
- `VolumeKey` names an NTFS volume by ASCII letter, normalized to upper case, and `VolumeKey.TryParse` accepts a volume spec such as `C`, `c:` or `C:\`. `RootKey` names any indexed root, a `VolumeKey` or a normalized directory path, with `IsVolume`, `TryGetVolume`, `FromDirectory`, `TryParse` and ordering by `CompareTo`; it has no `Letter`.
- `FileIndexOptions.Root` is a `RootKey`: a `VolumeKey` or a directory (`RootKey.FromDirectory`). The open derives the volume serial of a walked folder (the containing volume's serial, or zero when the platform does not report one); there is no public constructor for an arbitrary key and serial. A folder whose name ends in a space or a period is named in its extended-length form (`\\?\C:\...`); entry paths render without that prefix.
- `FileIndexOptions.Producer` is a `ProducerSelection`: `Automatic` (default) scans the MFT when the volume is eligible and otherwise walks, `MftOnly` never walks, `WalkOnly` never reads the MFT. `RootStatus.Producer` reports the producer that was selected and `RootStatus.MftUnavailable` the reason the MFT was not used. A directory root on an eligible NTFS volume is a view of the volume's block.
- `WindowsVolume.EnumerateAll()` returns `IReadOnlyList<WindowsVolume>`, a record of `Volume`, `RootDirectory`, `DriveType`, `IsReady`, `Format`, `IsIndexable` and a display `Reason`. `IsIndexable` is the predicate `Automatic` uses, so a removable NTFS volume is indexable. Read `IsReady` and `Format` instead of matching the reason text.
- Live USN watching per volume: `StartWatchingAsync`, `StopWatchingAsync`, `WaitForCatchUpAsync` and `RescanAsync` each take a cancellation token and return one `RootOperationResult` for the index's one root, with the live exception of a failed call in `RootOperationResult.Exception` (`RootStatus.Failure` holds the stored failure kind and message). Cancelling a start ends only that call; once any start on a watch request has settled, a failed one included, only a stop, disposal or a rescan that publishes a block that cannot be watched withdraws the request.
- `Changed` raises a `FileChange` with kind, name, path, previous path and journal timestamp; `Path` and `PreviousPath` are null when the row's ancestry could not be walked up to the root. `WatchChanged` raises one `WatchChange` for every watch state change and every fault: the root, its `RootWatchStatus` with a per-root `Version`, and the `WatchFault` (kind, exception and `IsRecovering`) when there is one.
- MFT scans return every non-DOS link. The broker restores names at the scan cursor, then the watch applies journal changes by name and parent.
- Root and apply faults recover automatically by rescanning the affected root.
- Cache blocks store their root key in page 0; a walked directory root is cached under a hashed file name (`D` plus 16 hexadecimal digits, then the serial), an MFT block is named for its volume (`<letter>-<serial>`) whatever the directory view that owns it, and a block whose name is not the one its stored key derives is discarded and rescanned.
- `RootStatus.Volume` (`VolumeKey?`) is the lettered volume under the root, so a consumer reads it from `Status` instead of collecting it from events. A bound offline directory view retains its volume; it is null for a blockless root rejected as absent at open, a root with no lettered volume and dump sources.
- A volume is identified by its full 64-bit serial, read once per open without elevation: `RootStatus.VolumeSerial` (`ulong?`), `CachedBlockFile.VolumeSerial` (`ulong`), the block header and the cache file names (sixteen uppercase hexadecimal digits) carry the same value, so an NTFS clone whose serial differs only in the upper half never shares or adopts its source's cache. A FAT or exFAT volume reports its 32-bit serial zero-extended.
- Persistent block cache: `FileIndexOptions.CacheMode`, `CacheDirectory` and `CacheTag`, plus `CacheDirectory.EnsureCreated`, `InspectCached` and `DeleteCached`. One owner lock protects each scan; different share keys or processes contend for the canonical slot.
- `FileIndex.Status` reports the root's `RootState`, `RootFailure`, `RootBlockStatus` and `RootWatchStatus`. An MFT-only root the MFT cannot serve reports `RootFailureKind.MftUnavailable` with `RootStatus.MftUnavailable` giving the reason and a volume-specific library message; applications choose their own contextual wording.
- `RootBlockStatus.LiveFileCount` counts the live non-directory rows in the shared block from the block header without scanning rows, covering the whole shared block rather than a directory view's subtree.
- `RootWatchStatus.CheckpointLoss` explains a rescan forced by the journal moving past a volume's position, with the journal size that would have retained it. `JournalCheckpointLoss.TryGetGrowthTarget`, `FileIndex.QueryUsnJournalSettings()` (the journal of the index's own root volume), `UsnJournalSettings.QueryMaximumRecommendedSize(volume)` (the smaller of 4 GiB and 5% of the volume's total size, rounded down to a multiple of 1 MiB) and `BrokerSession.GrowUsnJournalAsync` (returning a classified `UsnJournalGrowthResult` with `GrewAsRequested`, `GrewClampedToMaximumRecommended`, `GrewAboveMaximumRecommendedByOverride`, `GrewLessThanRequested`, `AlreadyAtOrAboveTarget` and `Unchanged` outcomes) support an explicit journal growth. The size asked of Windows is rounded up to a multiple of 1 MiB, and a journal that grew to less than that reports `GrewLessThanRequested`.
- `StartWatchingAsync` returns `JournalCheckpointUnresumableException` in `RootOperationResult.Exception` when it refuses a published block whose checkpoint cannot be resumed. The refusal retains the watch request; publishing a resumable block clears the refusal and starts the requested watch. `JournalCatchUpLostException` is carried by `CatchUpLost` watch faults and returned in `RootOperationResult.Exception` when `RescanAsync` exhausts consecutive catch-up retries, while `JournalCheckpointLoss.GrowthTargetRefusalReason` (`JournalGrowthTargetRefusalReason`) explains why a checkpoint-loss report cannot supply a journal growth target.
- `FileIndexOptions.ScanProgress` and `Diagnostics` report scan progress and block-file deletions. A scan reports `IndexScanPhase.Walking` (a directory walk) or `Scanning` (an MFT scan: records processed, which never decreases, out of the MFT slot count), then `Indexing`, then `Finished`, and never moves back to an earlier phase.
- Every MFT scan, local, dump and broker alike, writes its rows while the volume or dump is still being parsed.
- `MftScanOptions.IncludeFreed` imports freed MFT records as deleted rows.
- `FileIndexOptions.DirectoryWalk` takes a `DirectoryWalkOptions` with `PrunedDirectoryNames`, `PrunedDirectoryNamePatterns`, `PrunedDirectoryPaths`, `PrunedDirectoryAttributes` and `PruneDotDirectories`. A pruned directory is recorded but not entered, and the root is never pruned. MFT volumes ignore it.
- The block stores a library-computed scan shape of the walk and freed-record options, so a warm start under other options cold-scans without a cache tag change, and records `BlockValidationResult.WrongScanShape`. It also stores the walk's access-denied subtree count, so a warm start reports it.
- `BrokerSession` owns one elevated broker process per consumer session. `ElevatedEntryPoint.RunBrokerIfRequested` dispatches broker mode, and `BrokerDiagnostics.Enable` writes per-role diagnostics logs.
- `ElevationUtilities.TryAddDefenderProcessExclusions` adds Windows Defender process exclusions, elevating when needed.
- `MFTLib.TestExtensions`: an in-process broker harness, scripted watches, synthetic cache blocks, synthetic journal records and journal isolation for consumer tests.
- `FileIndex.ReadInlineContentAsync` returns the resident `$DATA` of small files read straight from their MFT records, one `InlineContentResult` per entry through an `InlineContentHandler`, with an `InlineContentOutcome` of `Returned`, `NotInline`, `Superseded` or `Unreadable`. It reads on demand from a local volume, directly or through the elevated broker, or from a saved dump, never stores content in the block, and does not consult file permissions. `FileIndex.CanReadInlineContent` reports whether the current block has such a reader, without promising elevation or read success. The Direct sample's `content` verb is its caller.
- The `VolumeAccuracy` developer tool (`VolumeAccuracy.exe DRIVE`) compares an independent directory walk with the index's live rows, restats differences, and an already-elevated process exits 3 when any unexplained difference remains.
- `VolumeAccuracy` compares every hard link as its own path in both passes. The usual restat and parent-change checks still apply before a path found only by the walk is reported as an unexplained `walk-only` difference.
- The package carries a Linux x64 native library, requiring glibc 2.33 and GLIBCXX_3.4.22, and XML documentation for the whole public surface.
- The Windows x64 native DLL statically links the Visual C++ runtime, so a consumer needs no redistributable. Release package validation inspects the packaged DLL with `dumpbin /dependents` and rejects `MSVCP*` and `VCRUNTIME*` imports.

### Changed

- The directory-walk producer is named Walk everywhere: `ProducerKind.Walk` (stored header value 2, so cached blocks stay valid) and `IndexScanPhase.Walking`. "Enumerate" now means only reading rows from an index.
- Directory-view Changed events are scoped by current or previous path, with view-bound entries; cross-view moves remain Renamed. Generation, row counts, exhaustion and checkpoint facts describe the shared volume block.
- Targets .NET 10; 0.2 targeted .NET 8.
- The MFT record size is detected at runtime instead of assumed to be 1024 bytes. A live volume accepts power-of-two sizes from 512 through 65536 bytes, and a saved dump accepts 1024 or 4096.
- Elevation runs through `IElevationProvider`, reached by `ElevationUtilities.DefaultProvider`. `TryRunElevated` takes an argument list and a `TimeSpan`, and passes each argument separately.
- Self-elevation returns false without attempting UAC when no interactive desktop is available, such as in CI or a service.
- The native progress callback passes a caller-supplied context pointer, then `recordsScanned`, `totalRecords` and `elapsedMs`, for volume and dump parses. `mft_api.h` is the shared declaration source for all production native exports. Consumer submodule updates rebuild and deploy the native library and managed assembly from the same revision.
- The block stores each distinct name once, by exact spelling, in an ASCII-or-UTF-16 byte pool with an in-block hash table. Rows hold a name identifier, name reads are validated when they happen instead of at open, and a query resolves its matching names once before testing rows. A cache block written by an earlier format is rebuilt on its first open. Directory root keys hold at most 1,981 UTF-16 code units.

### Removed

Each removed API is listed with its replacement.

- The public `MftVolume`, `MftResult`, `MftRecord`, `MftParseTimings`, `MatchFlags` and `MftPathUtilities` types: scans run through index sources and are queried through `FileIndex`.
  - `MftVolume.Open` with `ReadAllRecords`, `FindByName` or `StreamRecords` -> `FileIndex.OpenAsync` over `MftIndexSources.FromLocalVolumes()` or `BrokerSession.CreateIndexSource()`, then `Search`, `Enumerate` or `EnumerateRows`
  - `MftVolume.ParseMFTFromFile` -> `MftIndexSources.FromMftDumpFile(filePath, volume)`
  - `MftVolume.FindDirectories`, `FindFiles` and `FindRecords` -> `SearchQuery` with `IsDirectory` true, false or null
  - `MftVolume.GenerateSyntheticMFT` -> internal test support, used by MFTLib's own tests and Benchmark; `SyntheticBlock` and `SyntheticMftProducer` in `MFTLib.TestExtensions` build index cache blocks, not MFT dumps
  - `MatchFlags.ExactMatch` and `MatchFlags.Contains` -> `NameMatchMode.Exact` and `NameMatchMode.Substring`
  - `MatchFlags.ResolvePaths`, `MftRecord.FullPath` and `MftPathUtilities.ResolvePath` -> `FileEntry.Path`
  - `MftRecord` -> `FileEntry`: `FileName` -> `Name`, `RecordNumber` -> `RecordKey.RecordNumber`, `ParentRecordNumber` -> `Parent`, `InUse` -> `!IsDeleted`
  - `MftResult.ToArray` and `MftRecord.Materialize` -> `FileIndex.Search`
  - `MftResult.Timings` and `MftParseTimings` -> none; `FileIndexOptions.ScanProgress` reports scan progress
  - `bufferSizeRecords` parameters -> none
- `ElevationUtilities.IsElevated`, `CanSelfElevate`, `TryRunElevated` and `GetProcessPath`.
  - `ElevationUtilities.IsElevated()` and `CanSelfElevate()` -> `ElevationUtilities.DefaultProvider.IsElevated()` and `CanSelfElevate()`
  - `ElevationUtilities.TryRunElevated(string arguments, int timeoutMs)` -> `ElevationUtilities.DefaultProvider.TryRunElevated(IReadOnlyList<string> arguments, TimeSpan timeout)`; `TimeSpan.FromSeconds(60)` matches the 0.2 default wait
  - `ElevationUtilities.GetProcessPath()` -> `Environment.ProcessPath`
- Name filtering and path resolution in the native parser -> queries filter names and `FileEntry.Path` renders paths.

### Fixed

- A malformed record in the USN journal is an error instead of silently ending the walk of its buffer while the cursor moved past it: a live watch faults and recovers by rescanning, and a scan whose catch-up meets one fails.
- A native failure inside the parser, including a failed allocation or thread start, fails the scan instead of terminating the host process.
- A volume scan fails instead of returning a partial inventory when the `$MFT` attribute list or a `$DATA` extension record is unreadable or invalid.
- A scan writes one row for every non-DOS `$FILE_NAME` of a live file across its base record and the in-use extension records of the same base sequence, including a base record whose only non-DOS `$FILE_NAME` lives in an extension record (as NTFS leaves a large or heavily linked directory or file), so child rows under such a directory retain their parent.
- A volume whose clusters are larger than 128 sectors (128 KiB to 2 MiB with 512-byte sectors) scans instead of failing with `Invalid MFT record 0 magic`.
- A volume scan fails with a specific reason when an extension record of the `$MFT` is freed, reused, belongs to another file or does not hold the extent its attribute list names, instead of reading the wrong clusters as MFT records.
- A volume scan stops at the `$MFT`'s valid data length (on a mounted volume, the larger of the length on disk and the one the file system reports), so stale records in clusters allocated past it are no longer returned as live files.
- A scan of a mounted volume whose `$MFT` is growing fails with a message to retry it when the extents on disk do not yet cover the `$MFT`'s valid data, instead of omitting the records in the missing ones.
- A volume scan fails when the first `$DATA` attribute of the `$MFT`'s record 0 is named or does not start at the stream's first cluster, instead of numbering every record wrongly.
- The parser validates each record's update sequence array before decoding it, so a record with an invalid fixup is never read as data.
- Raw volume reads keep the sector alignment a noncached volume handle may require (destination address, offset and length), which Windows can impose on a volume handle even without `FILE_FLAG_NO_BUFFERING`.
- A volume scan fails when a run list in the `$MFT` bootstrap does not name exactly the clusters of the VCN range its attribute declares or has a sparse run, instead of reading a partial or repeated `$MFT`.
- A record whose resident `$DATA` value does not lie inside its attribute is treated as malformed, instead of reporting the declared length as the file's size.
- A volume scan counts in `SkippedRecordCount` every allocated record it cannot decode, including one without the `FILE` signature or with a malformed attribute chain, instead of only invalid fixups.
- A volume scan rejects an `$MFT` attribute list larger than the NTFS limit of 256 KiB, and can be cancelled while it follows the list's extension records.
- `Microsoft.SourceLink.GitHub` 10.0.401 moves the transitive `Microsoft.Build.Tasks.Git` past CVE-2026-62900.

## 0.2.0

### Breaking Changes

- Removed `MFTParse` class (use `MftVolume.ReadAllRecords()` or `MftVolume.FindByName()` instead)
- Removed `MftFileEntry` interop struct (internal; replaced by `MftRecord`)
- Replaced `uint matchFlags` with `MatchFlags` enum (`ExactMatch`, `Contains`, `ResolvePaths`) across all public APIs
- `FileUtilities`, `MFTUtilities`, and `Kernel32` are now internal
- `FindByName` now takes `MatchFlags` instead of `bool exactMatch` / `bool resolvePaths` (e.g. `FindByName(".git", MatchFlags.ExactMatch | MatchFlags.ResolvePaths)`)
- `MftVolume.BufferSizeRecords` settable property replaced with `bufferSizeRecords` parameter on `MftVolume.Open()`
- Removed `EnsureElevated()` (use `CanSelfElevate()` + `TryRunElevated()` instead)
- Removed `MftVolume.ResolvePath(ulong)` (use `ReadAllRecords(resolvePaths: true)` or `MftPathUtilities.ResolvePath()` with a lookup)
- Removed `MFTUtilities.GetFileNameForDriveLetter()` (use `MFTUtilities.GetVolumePath()`)
- Removed unused `Kernel32` P/Invoke methods (`CloseHandle`, `ReadFile`, `SetFilePointerEx`, `DeviceIoControl`)

### Improvements

- Added `MatchFlags` flags enum for type-safe filter options
- Added `CanSelfElevate()` and `TryRunElevated(string, int)` to `ElevationUtilities`
- Swappable native function indirection (`MFTLibNative`) for testability
- Swappable dependencies in `ElevationUtilities` for testability
- Extracted `MftVolume.ExtractDriveLetter()` helper
- Replaced magic numbers in `MftResult` with named constants (`NativeEntrySize`, `NativePathEntrySize`)
- Native error messages (e.g. "Volume is not NTFS", allocation failures) are now surfaced as `InvalidOperationException` instead of being silently ignored
- Fixed path resolution when filter is null
- Enabled `ContinuousIntegrationBuild` for deterministic NuGet DLLs

### Tests

- Expanded test suite from 16 to 80+ tests
- Achieved 100% line, branch, method, and full-method coverage
- Added admin-elevated test suite (`MftVolumeAdminTests`)
- Added coverage for `ElevationUtilities`, `MftResult`, `MftRecord`, path resolution, native mock indirection
- Added combined coverage script for admin + non-admin tests
- Tagged interactive UAC tests with `TestCategory("Interactive")`

## 0.1.2

- Initial public release
- MFT parsing with native C++ core
- Path resolution via `MftPathUtilities`
- `MftVolume.ReadAllRecords()` and `FindByName()` APIs
- Filename filtering (exact match or contains, case-insensitive)
- Configurable buffer sizes
- Self-elevation via `ElevationUtilities`
