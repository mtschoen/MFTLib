# Public API decisions

Owner rulings on the shape of the public surface, each with the reason it was made. Read this page before
proposing to remove, move or reshape a public member. A review that finds "MFTLib never calls this itself" or
"this is not an MFT primitive" has found a fact, not a reason: check the ruling here first, and reopen one only
with evidence that its stated reason no longer holds (for example, the consumers' needs have diverged).

Record every new ruling here in the same change that implements or files it: the decision, the reason, and
what would justify revisiting it.

## A refused watch start carries its checkpoint exception

**Decision (owner ruling 2026-12-29, [watch-start refusal issue 1764](/schoen/MFTLib/issues/1764#issuecomment-285639)):**
`StartWatchingAsync` returns a `JournalCheckpointUnresumableException` in `RootOperationResult.Exception`
when it refuses to resume the published block's checkpoint. The sealed `InvalidOperationException`
subtype is constructed by MFTLib. Consumers use watch state to let active watches or pending recovery
continue before advising a rescan.

**Reason:** the exception identifies the reason for that call's failure. `RootWatchStatus.CheckpointLoss`
can outlive the block it describes, and a status property would require pairing the result with a
separately timed read. A source failure still returns its own exception.

**Revisit only if:** consumers need to distinguish additional causes from the result of the same start.

## Releasing resident pages is an explicit consumer call

**Decision (owner ruling 2026-10-28, issue 861):** `FileIndex.ReleaseResidentPages()` drops the index's mapped block
pages from the process working set, and only a consumer calls it. MFTLib never trims on its own: no query, watch or
rescan releases pages. The call is advisory and safe beside concurrent readers (pages refault). Windows uses
`VirtualUnlock` on the unlocked view and Linux `madvise(MADV_DONTNEED)`.

**Reason:** the consumer knows its index's lifecycle and when it is acceptable to clear the cache. A trim inside
`Search` (per partition) was implemented and measured on a 10M-row synthetic index (`Benchmark.exe index --synthetic
10000000 --iterations 5`, median of 5): exact search went from 14.3 and 20.6 ms to 52.8 and 55.8 ms, and substring search
from 205 and 229 ms to 226 and 277 ms, because a repeated query refaults every page the previous one trimmed. That breaks
the 5 percent query-time bound, and only the caller can tell a repeat query from an idle index.

**Revisit only if:** a policy exists that trims without slowing repeated queries (for example a trim on a measured cold
first touch) and the owner approves MFTLib deciding when to clear its own cache.

## Release benchmark baselines are committed reports

**Decision (owner ruling 2026-11-13, refining the 2026-10-26 ruling B13):** Exactly one release report is committed,
as `Benchmark/baselines/<date>-<short sha>.txt`, measured on a quiet machine. A new report replaces the previous one in
the same change. It is the deliberate exception to the no-measurement-dumps rule (logs and raw captures remain
excluded), and it is the reference that `Benchmark.exe compare` runs against. Keep only scenarios the current runner
emits.

**The report stays (owner reaffirmed 2026-11-13):** no general rule against committing logs, raw tool output or
measurement dumps applies to this file, whichever instruction file, memory note or reviewer states that rule. A change
that deletes the report without committing its replacement, or that moves it to an attachment, artifact or release
asset, contradicts this ruling: close it instead of merging it.

**Reason:** people browsing the code can see the results beside it. Benchmark numbers need a quiet machine, so CI
runners that share load do not capture it.

**Freshness (owner ruling 2026-11-27):** the report tracks main through an automated refresh, the
`benchmark-report` workflow ([quality gates](quality-gates.md#benchmark-report-refresh)). The rulings that shaped it:

- It captures on the owner's quiet benchmark workstation, the same hardware as the report it replaces, so numbers stay
  comparable. The runner label `benchmark-quiet-host` selects it.
- It runs nightly, only when main has commits other than the report bot's own since the measured revision, and on
  manual dispatch. It never runs on every push.
- It publishes the way `TEST-REPORT.md` is published: a bot commit to main by `test-report-bot`.
- There is no lease broker. A quiet gate waits up to 30 minutes for the box to quiet; if it never does, the run files
  the issue "Benchmark needed when the box is quiet" and ends without failing.

**Revisit only if:** the owner approves a different home for the report, or a lease broker for a clean machine
replaces the quiet gate.

## The nightly coverage floor gates each figure on its own threshold

**Decision (owner rulings 2026-12-07 and 2026-12-15, [issue 1316](/schoen/MFTLib/issues/1316)):** the nightly run
fails when any gated coverage figure is below its own tracked threshold, which started at 80 percent and is raised alone:
the combined managed line and branch, Windows native line, and Linux native line, function and branch. Windows native
branch is not gated, because the collector records no native branch data. The thresholds are one
file, `tools/nightly-coverage-floors.json`. A figure that is missing, unreadable or not a number fails closed. The
failure and the nightly alert name the figure, its value and its threshold. Pull requests and merge-train runs never
fail on these thresholds. The Windows native step collects every non-admin test (`TestCategory!=RequiresAdmin`), and the
Linux native figures come from `gcovr --exclude-throw-branches`. The decrease alert stays beside the floor and ignores
drops under 0.1 points; the figures recorded in the same file catch slow erosion.

**Combined managed coverage (owner ruling 2026-12-15, [issue 1475](/schoen/MFTLib/issues/1475)):** the managed line and
branch figures that are gated are the Windows and Linux coverage combined: a line or branch counts as covered when either
platform's tests run it. The combination is exact (coverlet JSON, per-branch identity). Owner ruling 2026-12-19
([issue 1580](/schoen/MFTLib/issues/1580)) refines the 2026-12-15 generated-source rule ("cover it if you can,
otherwise exclude it"): cover each reachable generated `*.g.cs` stub through a test that calls the real entry point on
the platform where that call exists; exclude only stubs no test can reach on any platform (via
`[ExcludeFromCodeCoverage]`) and, on each platform, the stubs that belong to the other platform's calls (via Coverlet
`ExcludeByAttribute`). No hand-written file leaves the denominator, and `tools/combine_coverage.py` keeps `/_/`
deterministic-root and `obj/<platform>/<configuration>/` path normalization so covered generated sources combine across
platforms. The Linux managed coverage run is a Release build, a skipped
Windows run leaves the combined figures not measured, and
the per-platform managed figures are published but neither gated nor alerted on.

**Reason:** a floor that fails the run keeps coverage from sliding unnoticed, and one threshold per figure lets each be
ratcheted toward 100 percent where that is reachable. The smoke selection measured Windows native line coverage at 42
percent only because it ran 17 tests; the full non-admin selection reaches 96.6 percent in about 80 seconds. GCC adds an
exception-unwind edge to every call that may throw, which made Linux native branch coverage 75 percent for reasons that
are not control flow in the source.

**Revisit only if:** the owner changes which figures are gated, or the Windows collector gains native branch data.

## Release baselines include MFT enumeration throughput

**Decision (owner ruling 2026-11-05):** `Benchmark.exe mft-enumeration` measures records per second through the
production dump-source `FileIndex` scan and its row and name-matching passes, and ships in 0.3.0. The committed release report
under `Benchmark/baselines/` includes its four `mft-enumeration-*` blocks beside the index and directory-walk blocks.
A pull request that claims or risks a performance change pastes `compare` output for the affected scenarios, as
[quality gates](quality-gates.md#performance-claims-in-pull-requests) describe. The 0.3.0 release waits for the first
quiet-machine report that contains these blocks. This ruling also changes B13's reference: instead of a fixed retained
file, the one committed release report is the reference for both the release checklist and pull requests, and a
scenario that report lacks has no reference rather than a failed comparison.

**Reason:** performance work was unmeasurable without an enumeration baseline. The owner could not tell whether a
name-filtering refactor moved enumeration speed, because no current scenario measured it; the remembered figure of about
3M records per second came from baselines of scenarios retired in PR 619 and deleted in PR 826, which `compare` cannot
read. A fixed retained file let the release
checklist and the pull-request rule name different references.

**Revisit only if:** the production scan path changes so that a dump-source `FileIndex` open no longer exercises the
parser and block writer that consumers use.

## Windows native releases target plain x64

**Decision (2026-10-16):** the Windows Release native library targets plain x64
(SSE2 baseline). AVX and AVX2 are not required. The Release compiler uses its
default x64 instruction set. Release validation inspects the DLL extracted from
the package, permits reviewed CPU-dispatched static-runtime routines, and rejects
advanced instructions elsewhere. A separately rebuilt AVX2 package is a required
negative control for that inspection.

**Reason:** six alternating runs per variant on one 8M-record synthetic dump
showed AVX2 1.3 percent faster for bounded parsing and 3.0 percent slower for
broker streaming. Both differences were within the reported run-to-run spread;
the measurements included managed materialization rather than isolating native
parse time. An unconditional AVX2 build can fault on AVX-less x64 CPUs, including
Intel Jasper Lake. That CPU restriction has no demonstrated benefit here.

**Reaffirmed (2026-12-05, owner, on the 0.3 workloads):** the 2026-12-04 measurement on
the owner's workstation compared the plain build against an `/arch:AVX2` rebuild from the same commit on
the native parse, the dump-source full scan and inline content reads over synthetic dumps.
In the uncontaminated phases, the direction varied between runs and no workload showed a
repeatable improvement. In the quietest run the native parse stage took 395.0 ms
(median) plain and 378.3 ms AVX2, and the native total 785.8 and 782.0 ms. The repository
has no hand-written vector code, so the flag only changes compiler auto-vectorization of
the native parser, and in that run the read stage (about 730 ms, overlapping the parse)
bounded the native total. Broker streaming and live-volume scans
were not measured; they add transport and disk I/O on top of the same parse, so the owner
ruled without them. Evidence: counts above and issue 1059.

**Revisit only if:** new representative measurements justify an explicitly
approved baseline change, or separately dispatched optimized paths retain the
plain-x64 baseline and demonstrate a repeatable improvement.

## Windows native builds pin one Windows SDK

**Decision (2026-12-03):** `MFTLibNative.vcxproj` pins `WindowsTargetPlatformVersion`
to `10.0.28000.0`, and every Windows builder installs that SDK. The static C runtime
comes from the SDK's `libucrt.lib`, so an unpinned `10.0` (newest installed SDK) let
runners link different runtime code. SDK 28000 adds CPU-dispatched `strnlen` and
`wcslen` to the DLL; both read `__isa_available` and reach their AVX2 loops only at
the AVX2 level, with SSE2 and plain-C fallbacks, so they join the reviewed list.

**Reason:** a runner with SDK 28000 failed the plain-x64 check while another runner, on
26100, passed; the owner chose one pinned SDK over per-machine drift, and the newer
SDK once its dispatched routines were verified.

**Revisit only if:** a newer SDK is adopted; reverify every unreviewed routine the
instruction check reports for it before moving the pin.

## Metadata reports observations and freshness without hidden reads

**Decision:**
the index reports the filesystem metadata it actually observed and its freshness, without implicit filesystem
reads to refresh it. A journal event's timestamp is event time (`FileChange.Timestamp`), not a filesystem
last-write observation. `RowFlags.LastWriteTimeUnknown = 32` tracks unknown last-write time alongside
`RowFlags.SizeUnknown = 8`. Both `FileEntry` and `IndexRow` expose `IsLastWriteTimeKnown`, and `IndexRow`
exposes `LastWriteTime` and `Attributes` for full row-column parity with `FileEntry`. Rows with
`LastWriteTimeUnknown` read `LastWriteTime == DateTime.MinValue` and are excluded when `SearchQuery` specifies
`LastWriteTimeMinimum` or `LastWriteTimeMaximum`, matching `SizeUnknown`.

**Amended (owner ruling 2027-01-02, [missing file sizes, issue 1835](/schoen/MFTLib/issues/1835)):**
Retain the last observed size as an estimate on data changes and refresh the size on final close
when an explicit broker refresh obtains a new observation. `IndexRow.LastObservedSize` and
`FileEntry.LastObservedSize` return the observed byte length, including zero, or null for no observation.
With `IsSizeKnown` false, a non-null value is only an estimate. `Size` returns zero and size bounds
exclude the row. This lets cache-only reports rank large files during writes without opening files or
silently treating estimates as exact. Reading either property performs no refresh.

The journal applies these freshness rules through `BlockWriter` under the block's access scope with the
descriptor word written atomically. A create or hydration of an unseen row starts with no observation.
A content modification (`DataOverwrite`, `DataExtend`, `DataTruncation`) sets both unknown flags,
retains any observed length on every live link and zeroes the last-write column.
`BasicInfoChange` zeroes the last-write column, sets
`LastWriteTimeUnknown` and keeps the size with its flag. Rename, move, close and every other reason update the
parent, name and attributes only. The walk producer stamps root row 0 with the root directory's real
attributes and last-write time, or sets `LastWriteTimeUnknown` when the directory cannot be read; it never
reads the clock. A rescan writes the producer's observations and clears an unknown flag only
for a row and field whose producer obtains a known value. An MFT record with
no usable size remains size-unknown, one whose last-write time cannot be read or represented is stored
last-write-time-unknown, and a walk root whose metadata cannot be read remains last-write-time-unknown.

Journal invalidation acts on the record's own file reference only, and catch-up reaches a journal position rather
than an atomic metadata snapshot. Creating, renaming or deleting a child need not emit a journal record for the
parent directory, and the mutator neither invalidates the parent nor substitutes the child's event time, so a
watched directory's `LastWriteTime` remains the last observation of its own record until a parent record or rescan
changes it; callers that need the current directory time stat the directory or rescan. Because NTFS coalesces
repeated writes on an open handle until close, a file held open by a writer whose initial record preceded the
armed cursor can change size and time on disk with no further journal record until close, allowing a watched row
and a fresh scan to hold different known values. An applied close invalidates only the fields affected by new
data or basic-information reasons for that open cycle; callers that need current file metadata take a fresh
observation or rescan after writers close.

**Reason:** the owner wants fast read-only queries and explicitly chose honest freshness over hidden reads, plus
full `IndexRow` column parity so row loops never need `ToEntry()` just to inspect `LastWriteTime`,
`IsLastWriteTimeKnown`, or `Attributes`. Replacing a scanned last-write value with a rename's
later event time would incorrectly match a recent-write query. Journal-created entries also lack
metadata the journal does not carry, and journal modifications (`DataOverwrite`, `DataExtend`, `DataTruncation`,
`BasicInfoChange`) invalidate the affected fields until a new observation.

**Revisit only if:** consumers need freshness information that the distinction between known,
estimated and unobserved values cannot express.

## A subtree anchor belongs to the queried view's current root block

**Decision:**
all three query forms (`Search`, `Enumerate`, and `EnumerateRows`) reject `Subtree = default(FileEntry)` with
`ArgumentException` on call entry. They then validate a non-null `Subtree` anchor, through one shared helper,
against the snapshot actually borrowed by the query. They throw `ObjectDisposedException` when the anchor's block
has been released, and `ArgumentException` when the anchor belongs to another `FileIndex` or another view of the same
volume, belongs to a replaced root block, or has been superseded by row reuse. The anchor's `RootBlock` must be the
borrowed one, naming both the mapping and the querying view. A retained handle remains readable against its original block
until disposed, and rescanning another root does not invalidate an anchor whose own root block remains current;
the root block is compared, not the whole snapshot. Callers reacquire an anchor from the current index for a new
query after the anchor's root is rescanned.

**Reason:** MFTLib issue 844 rulings 5 and 15 give each view its own query and anchor scope, even when mappings are shared.
Private root ordinals and row numbers are coordinates, not ownership, and `default(FileEntry)` is
not a valid subtree anchor. The audit reproduced a C-root volume selecting D-root rows in another index,
including after the first index was disposed, as well as an old directory handle selecting a different directory
at the same row after rescan and `default(FileEntry)` silently returning an empty result. Comparing whole
snapshot identity would overcorrect when another root rescans while the anchor's root block stays current.

**Revisit only if:** consumers need an explicitly specified rebinding operation that verifies directory identity
across block replacement.

## ProducerSelection selects, ProducerKind observes

**Decision (owner rulings 2 and 3 and owner answers 1 to 3 of [issue 844](/schoen/MFTLib/issues/844)):** a consumer
names a `RootKey` in `FileIndexOptions.Root` and a `ProducerSelection` in `FileIndexOptions.Producer`; the library
reads the volume facts once at open, before cache lookup, and picks the producer. `ProducerSelection` is `Automatic = 1`
(the MFT when the volume is eligible, otherwise a directory walk with the reason on `RootStatus.MftUnavailable`),
`MftOnly = 2` (the MFT or `RootFailureKind.MftUnavailable`, never a walk) and `WalkOnly = 3` (never touches the MFT
source); the default value and every undefined value are rejected before filesystem side effects. `ProducerKind`
(`Mft = 1`, `Walk = 2`) stays the observed producer in `RootStatus.Producer`, `IndexRecordKey.ProducerKind`,
`CachedBlockStatus.ProducerKind` and the block header. A root is a `RootKey`; no wrapper type carries it.

**Amended (owner ruling 2026-12-26, [issue 1693](/schoen/MFTLib/issues/1693)):** the directory-walk producer is
named Walk everywhere, public and internal: `ProducerKind.Walk` (header value 2, unchanged) and
`IndexScanPhase.Walking`. "Enumerate" means only reading rows from an index (`Enumerate`, `EnumerateRows`); `Mft`
and `Scanning` stay for the MFT producer. **Reason:** one thing had two names, and "enumerate" had two meanings.

Eligibility is one predicate over the volume facts, checked in this order with the first failure winning:
`PlatformWithoutMft`; a root with no drive letter (a UNC path or an unlettered mount point) is `NotLocalVolume`;
`VolumeNotReady`; a drive type other than fixed or removable is `NotLocalVolume`; a format other than `NTFS`
(`OrdinalIgnoreCase`) is `NotNtfs`; a null `MftSource` is `NoMftSource`. A removable NTFS volume is eligible.
`WindowsVolume.IsIndexable` is the same predicate with a source assumed present. Unreadable volume facts are
`VolumeNotReady`, never an exception from `OpenAsync`.

The null-source check is last and applies only when the open must produce: an eligible volume with a cached MFT
block that the cache mode admits adopts it as `Producer = Mft` with no source (file-wizard's cache-only host opens
that way). A later rescan or catch-up that needs the source fails with `RootFailureKind.MftUnavailable` and
`MftUnavailable = NoMftSource`, keeps the retained block and never walks. Only when there is no adoptable block does a
null source make Automatic walk with `NoMftSource` (and `MftOnly` fail with it).

Automatic falls back to a walk only for eligibility reasons, and `BrokerUnavailable` and `ElevationDeclined` count
as eligibility reasons at an open's cold scan: a broker launch refused by the user or timed out is a fact about
the host, like a non-NTFS format. A mid-scan failure never walks; it is `ProducerFailed`. The producer is fixed for the
index lifetime: a rescan keeps it, and a broker launch or elevation failure during a rescan settles as
`MftUnavailable` with the reason, keeps any retained block and never walks. `RootStatus.Producer` is null only when
the root directory is missing at open (`Offline`); `RootStatus.MftUnavailable` means "the MFT could not be used at the
last selection or scan attempt" and a successful MFT publication clears it. `MftOnly` reports `Producer = Mft` even
when ineligible, and its rescan returns the same failure without touching the source.

**Reason:** selection and observation are different questions. Before this ruling a consumer classified each root
itself (git-wizard's `WindowsRootClassifier` already disagreed with the library on removable NTFS), built a
wrapper type to carry its answer, and could not index a directory on an NTFS volume without walking it. One library
predicate and one fallback rule remove the copies, and a fallback that is limited to facts known before the scan keeps
"an MFT failure never selects a walk" true.

**Revisit only if:** a choice is needed that `ProducerKind` cannot identify in a block header, or a consumer needs
a mid-scan fallback.

## RootStatus publishes the volume, and FileIndex.RootEntry returns the root entry

**Decision (owner rulings 2026-12-05, group G2 of the 0.3 audit,
[issue 1130 comment](/schoen/MFTLib/issues/1130#issuecomment-201218)):**
1. `RootStatus.Volume` is a `VolumeKey?`: the lettered
   volume under the root, fixed when the index opens. It is read under the same state lock and from the same resolved
   root as `VolumeSerial`, so a status never disagrees with an event already delivered for that root, and rescans,
   replacement publication and watch changes never alter it. A bound directory view that reads Offline because its
   directory is absent from the published block (including at open) retains its volume. It is null for a blockless root
   rejected as absent at open (which never reached selection), for a root with no lettered volume, and for dump sources;
   none of those can raise a watch state change. `VolumeSerial` stays as ruled below.
2. `FileIndex.Root()` is renamed `FileIndex.RootEntry()`. Its existence, signature and refusal text are unchanged.

**Reason:** git-wizard rebuilt each root's volume from watch state events into a `RootKey` to `VolumeKey` map
because the status did not carry it; a read of `Status` replaces the map. `Root` means `RootKey` everywhere else on
the surface (`RootStatus.Root`, `FileIndexOptions.Root`, `FileEntry.Root`), so a method named `Root` that returns an
entry misleads a reader.

**Revisit only if:** issue 915 redefines the volume identifier.

## RootStatus publishes the reported volume serial

**Decision (owner ruling 2026-10-28, issue 844 ruling 17; width by owner ruling 2026-11-20,
[issue 979 comment](/schoen/MFTLib/issues/979#issuecomment-180606)):**
`RootStatus.VolumeSerial` is `ulong?`, publishing the full serial the file system reports for the containing volume,
already resolved at open. The volume serial is 64 bits everywhere: `RootStatus`, `CachedBlockFile`, the block header
and the cache file names all carry the same full value, and every comparison uses all 64 bits. An NTFS volume reports
64 bits; a file system with a 32-bit serial (FAT, exFAT) reports it zero-extended. Internal zero maps to null at the
public boundary. Linux roots, network shares, unlettered mounts, volumes without a reported serial and dump sources
report null, as does a blockless root rejected as absent at open. A directory view attached to its volume's block but
missing its directory row retains its resolved volume serial while Offline, whether on its first status at open or
later. No substitute identity is invented.

**Reason:** git-wizard keys dismissed journal warnings by serial in
`GitWizard/Watch/IndexVolumeChangeSource.Journals.cs` (`GitWizardConfiguration.IgnoredJournalWarnings`)
and prints it in cache-status lines in `GitWizard/MftIndexCacheStatusFormatter.cs`.
USN journals exist only on serial-bearing NTFS volumes; file-wizard reads no serial.
The full width is required because `ntfsclone --new-half-serial` rewrites only the upper half of an NTFS serial, so a
clone and its source share the lower 32 bits, the record slots and the sequence numbers: with a 32-bit identity they
share cache file names, pass cache admission for each other and collide in consumers that key by serial. A split
public and internal identity would leave the file names colliding.
The Watch sample prints the serial as sixteen uppercase hexadecimal digits or `none` in its status output.

**Revisit only if:** a consumer needs a stable volume identity on a platform without serials.

## A directory root on an NTFS volume is an MFT view of the volume block

**Decision (MFTLib issue 844, rulings 3, 5 and 15):** a directory `RootKey` on an eligible volume reads the
whole-volume MFT block and is rooted at the row the directory's path resolves to (`ViewRoot`). The view's row and
sequence number are rechecked at publication, after each applied journal batch and at query admission; a directory the
journal renamed away or deleted reads as `RootState.Offline` with no block and empty queries (the block stays mapped
and watched), and as `Ready` again when the path resolves again. `Find` accepts paths under the view, either spelling
of separators and (on Windows) case; `Root` is the view root and its `Parent` is null; paths are the real full paths.
Unscoped queries are restricted to the view by an implicit subtree, decided per row by a two-bitset verdict cache
shared by a query's partitions, so each directory's ancestry is climbed once per query. `Changed` reports a change when
its current or previous path is inside the view, including its root itself. A cross-view move reaches both views as
`Renamed`, with entries bound to the receiving view. `QueryUsnJournalSettings` serves a view of a volume
and refuses a walked root.

**Reason:** the MFT scan costs one pass for the volume however many directories are indexed, a walk costs one pass
per directory, and both consumers index directories on NTFS volumes. Climbing instead of re-walking keeps results
identical to the volume's own index.

**Revisit only if:** consumers need a scope other than resolved-path containment for queries or changes.

## Every MFT block is named for its volume

**Decision (issue 844, slice 4):** an MFT block's file is `<letter>-<serial>.mlix` whatever the root of the view that
owns it; a walk block keeps the name derived from its own root key (`<letter>-<serial>` for a walked volume root,
`D<hash>-<serial>` for a directory). Warm start still discards a block whose stored producer differs. An Automatic
fallback of a volume root therefore keeps its cache slot, and a directory root's fallback releases the volume slot and
takes its directory slot.

**Reason:** the block is the volume's, so its identity is the volume's; views of one share key find the same file and
share one owner lock (MFTLib issue 844, ruling 5). Different share keys contend for that slot.

**Revisit only if:** blocks stop being one per volume.

## Volume scan sharing

**Decision (MFTLib issue 844, rulings 3, 5 and 15):** eligible live MFT roots whose resolved directory exists at open
attach to one process-wide `VolumeScan` per share key. The key is the `MftIndexSource` instance by reference (null is
a value), volume, serial, normalized full cache directory (Windows ordinal-ignore-case, ordinal elsewhere), and exact
`CacheTag`. Disabled caching uses a null directory; Persistent and ExistingOnly share a key. Walks, dumps, ineligible
MftOnly roots and roots missing at open own private scans. Each `FileIndex` owns an `IndexView` with its root,
resolved path, block handle, borrows, disposal, event delivery, watch request and outstanding fault.

| Event | Contract |
| --- | --- |
| First open | Creates the scan and settles by warm adoption or cold production. |
| Concurrent open | Joins the settle; a published block attaches under the write gate without another scan. |
| Cache-only open | Awaits the warm verdict; declines a cold settle or blockless manual rescan without waiting for production. |
| Writing joiner of a cache-only settle | Waits for its verdict, then joins one writing settle if it remained blockless. |
| New open after failed settlement | Retries settlement; already attached views observe the scan's outcome. |
| Automatic MFT-unavailable result | Each Automatic view detaches and settles one private walk; MftOnly siblings retain the failure. |
| Cancelled open | Detaches that view; remaining views retain production. Cancellation reports the caller's token after cleanup. |
| View disposal | Refuses new access, cancels its waits and queries, drains its own borrows and deliveries, and withdraws its request. |
| Last detach | Cancels and drains scan work, releases retired/current mappings and the owner lock, then completes Closed. |
| Reopen racing last detach | Waits for Closed before acquiring canonical ownership. |

Settle mode is fixed at lifecycle-gate acquisition: Persistent when a joined view writes, otherwise ExistingOnly.
An earlier attached writer is not a joiner of a later cache-only settle. A cache-only view declined during writing
records its own CacheDeclined, CacheIdentityMismatch, InUse or CacheDirectoryUnusable and lends no block until
its successful RescanAsync. A cache-only view that opens after a private fallback block was published records the
refusal that block was published with and likewise lends no block.
The scan's root is its volume, independent of the directory of the creating view. Cache directories are resolved
once at open so a later current-directory change cannot retarget canonical operations.

One watch serves the nonempty set of requesting views. Each view reports shared watch state with its own IsRequested.
Stopping one request leaves the other requests running and consumes only that view's outstanding fault. The last stop
retires and drains the watch and prevents rescan/recovery restart. Changed reaches every attached view whose current or
previous change path matches `RootPathMatcher.TryMatch`; a block-root view receives every change.
WatchChanged reaches every attached view in version order, faults included, except that a Subscriber fault reaches
only the throwing view, once per watch generation per view. Volume, Apply, Channel, Recovery, RescanRestart and
CatchUpLost faults are recorded as outstanding on the views requesting the watch at settlement; a Subscriber fault is
recorded on the throwing view only while it requests the watch or its stop is draining it. Outstanding faults are per
view; a superseding consumer start clears the prior instance's copies, while a refused start preserves them.

Manual rescans have at most one running and one pending production. Calls join the pending production until it takes
the lifecycle gate; later calls queue another, so no caller receives a production started before its call. Cancelling
or disposing one caller ends only its wait; the last departing caller cancels and drains that production. Automatic
recovery remains one ticket per scan and is independent of manual coalescing. Block generation, live rows, skipped rows,
capacity exhaustion and checkpoint-loss facts are shared.

A directory missing at open remains Offline on a private scan. A directory that later disappears from the block
becomes Offline and returns to Ready at its resolved final path; links are resolved once per open. Diagnostics and
progress fan out to attached views, diagnostics deduplicating equal delegates and progress carrying each receiving Root.
TimeProvider, DirectoryWalk and scan hooks come from the creating view; query/disposal hooks remain per view.
Scan messages name the block root; view refusals and cache-only declines name the view key.

**Reason:** one MFT pass and one journal watch per volume regardless of how many roots a consumer registers.

**Revisit only if:** sharing is wanted across processes or across share keys.

## OpenAsync validates root keys and producer choices before filesystem side effects

**Decision:**
`FileIndex.OpenAsync` validates `FileIndexOptions` up front, before creating `CacheDirectory` or running any producer:
a null `Root` on a non-dump open throws `ArgumentException`, a default `RootKey` throws `ArgumentException`, an
undefined `ProducerSelection` (zero included) throws `ArgumentOutOfRangeException`, and a dump source with
`ProducerSelection.WalkOnly` throws `ArgumentException` (a dump is an MFT inventory).

**Reason:** blank roots, missing roots, and undefined enum values are caller configuration bugs that must fail fast with no filesystem
side effects.

**Revisit only if:** never; configuration validation before side effects is a baseline contract.

## Cold production failures settle per root across both producers

**Decision:**
a cold-production failure on a `ProducerKind.Walk` root settles that root as `RootState.Failed` with
`RootFailureKind.ProducerFailed`, matching `ProducerKind.Mft` and
`RescanAsync`. A failed rescan preserves the previous block and reports `RootStatus.Failure` with
`RootFailureKind.ProducerFailed`. Argument validation performed at admission (null options, null `Root` on a non-dump open, an undefined
`CacheMode`, a missing cache directory, dump-source option conflicts) throws before any root is produced. A root
whose production cannot start or fails for an operational reason settles as `RootState.Failed` with
`RootFailureKind.ProducerFailed`. An MFT-only root whose volume the MFT cannot serve (including a null
`FileIndexOptions.MftSource` when the open must produce) settles as `RootState.Failed` with `RootFailureKind.MftUnavailable` instead. Caller cancellation (`OperationCanceledException`) aborts the operation, and a
cancelled `OpenAsync` releases its adopted block.

**Reason:** the producer is selected per root so an application can open indexes over MFT-scanned and directory-walked
roots alike. An operational production failure must have the same status reporting regardless of the selected
producer, both during initial open and during rescan. Missing roots settle Offline, and a walk skips
missing or inaccessible subtrees; neither is an operational producer failure by itself.

**Revisit only if:** a consumer explicitly asks for a throwing open mode on operational producer failures.

## A replaced block copy is released once nobody reads it

**Decision (owner, 2026-12-22; MFTLib issue 1638):** MFTLib releases the block copies a watch growth replaced once the
garbage collector shows that nobody is reading them, and prompts that collection by reporting their size as memory
pressure. The owner accepted about one extra background collection in the host process per growth. The growth policy is
unchanged. The mechanism is in [query lifetime](query-lifetime.md), "Block lineage".

A `FileEntry` holds its view's `RootBlock`, which holds one shared `MappedBlock` lineage. A held handle keeps that
lineage's current mapping only: not a mapping the lineage replaced, the scan, other views or a later lineage. The
16-byte layout holds (`RootBlock?`, `uint` row index, `uint` incarnation); the root ordinal comes from
the block. Queries acquire their view's borrow counter before the mapping's counter and return in reverse.
Closing a view invalidates its handles and drains only its borrows. Last-detach teardown drains and releases every
current and retired mapping regardless of held handles; an unreachable retired MappedBlock finalizes independently.

**Reason:** steady renaming grows the block again and again at the same size, so copies kept for the life of the watch
cost 147 to 224 bytes per name change on a 3-million-file volume, without bound. An unborrowed handle read takes no count
a release could wait for, and counting each read slowed the consumer loop by 4 to 7 percent on one thread and about 24
times on 16, so the collector is what proves that no read is left. It cannot see mapped memory, so without the reported
size nothing would prompt it to look. MFTLib issue 844 ruling 5 requires independent view lifetime over shared storage,
and a handle cannot pin unrelated blocks or a rescan's replacement.

**Revisit only if:** a consumer needs a handle to pin a consistent multi-root view, or the prompted collections measurably
hurt a consumer.

## FileEntry handles are bound to the row's sequence number

**Decision:**
`FileEntry` captures the row's incarnation at construction (the `ushort` sequence number of a record row, the reuse
counter of a link row; a walk block, which the journal never mutates, captures zero). `BlockWriter.TryWriteRow`
stores the supplied NTFS sequence number exactly, publishing it before it overwrites the columns. A handle is
bound to the NTFS file reference (record number plus sequence number) it was created from. Distinct references
never alias; a reference NTFS itself reuses (a freed record's incremented sequence handed to the next file) is the
same reference, and the library does not pretend otherwise. The journal ignores a delete or other mutation whose
record names a different sequence number than the live row holds, because it belongs to an earlier incarnation a
scan already superseded. A create that rewrites a live row with the same number is a refresh. When a journal create reuses a deleted record's slot,
previously retained handles do not silently alias the new file: `IsDeleted` reads `true`, `Open` and `OpenStream` throw
`FileNotFoundException` without an open-by-id call, `Children` returns empty, `Subtree` queries reject the
superseded anchor with `ArgumentException`, and reading overwritten row columns (`Name`, `Path`, `Parent`,
`IsDirectory`, `Size`, `IsSizeKnown`, `LastObservedSize`, `LastWriteTime`, `IsLastWriteTimeKnown`, `Attributes`) throws `InvalidOperationException`.
Equality (`Equals`, `GetHashCode`, `==`, `!=`) compares the view's root block, row index and sequence
number. A rename or move of the same file keeps its sequence number, so its handles stay live. `FileChange.Entry`
of a `Deleted` notification whose slot was later reused reports `IsDeleted`; callers read `FileChange.Name`, `Path`,
`PreviousPath` and `Timestamp` for the event facts.

**Reason:** NTFS reuses MFT segment numbers when creating new files after deletions, and `BlockFile.SequenceNumbers`
already stores a `ushort` per row, so binding `FileEntry` to it prevents silent data corruption (opening or querying the
wrong file through a retained handle). MFTLib issue 844 ruling 5 also requires two views
of the same row to remain distinct handles, with their own root and anchor scope.

**Revisit only if:** consumers require cached tombstone snapshots of overwritten columns on superseded handles
beyond `IsDeleted`.

## A sequence number is stored as NTFS supplied it

**Decision:**
MFTLib never invents a sequence number. `BlockWriter` stores the NTFS sequence number exactly as supplied. A
`FileEntry` is bound to the NTFS file reference (record number plus sequence number). Distinct references never
alias, and a reference NTFS itself reuses is the same reference. The journal ignores a delete or mutation whose
sequence number differs from the stored live row. Synthetic test data that reuses a slot supplies an incremented
sequence number the way NTFS does.

**Reason:** NTFS increments the sequence number when it frees a record, so any library-side advancement stores a
number the volume disagrees with, and open-by-file-reference then misses. Three review rounds showed every
advancement heuristic fabricating references under freed-record scans and catch-up replay.

**Revisit only if:** a producer exists that cannot supply the volume's sequence number and a consumer needs
identity from it.

## IndexRecordKey carries the handle's sequence number

**Decision (2026-12-16):** `IndexRecordKey` is a non-positional record struct with required init-only `Root`, `RecordNumber`, `ProducerKind` and `SequenceNumber` properties, so code that builds a key cannot leave out the sequence. `FileEntry.RecordKey` uses the sequence captured when the handle was created, including after the row is reused. Walk keys use sequence zero and hold only within one scan. The key carries no volume serial.

**Reason:** NTFS reuses record numbers. Without the sequence, a retained key for a deleted file aliases the replacement in consumer dictionaries. Hard links of one file retain the same record and sequence and therefore the same key. Init-only properties allow later identity fields without another positional constructor break.

**Revisit only if:** a consumer needs identity across volumes or across walk scans; either requires additional identity rather than changing the captured sequence rule.

## FileEntry identity is validated per access without a lock

**Decision:**
Identity is validated per access, with no lock and no fence on the read path. Column reads are not serialized
against the journal writer. The writer publishes the new sequence number before it overwrites the columns, so a
read that straddles a slot reuse can return the replacement's column once, and the next access throws. A caller
that needs identity and columns together re-checks `IsDeleted` after the read, or uses the `FileChange` event
fields.

**Reason:** The window is a handful of instructions per read and needs a retained handle to a deleted file whose
record NTFS reused at that instant. The same tear already exists for same-file updates, where size is written
before name, and a sequence re-read would not close it. Closing both would need a per-row generation counter with
fences on the hottest read path, which the owner rejects.

**Revisit only if:** a consumer shows a column read that must be exact without a caller-side `IsDeleted` re-check.

## Elevation helpers live in MFTLib

**Decision (API review finding F9):** `IElevationProvider` and `ElevationUtilities` are public in MFTLib.

**Reason:** both consumers need identical elevation behavior, so the shared implementation belongs here:

- Both decide broker-backed versus in-process scanning with `IsElevated()` and `CanSelfElevate()`, which is a
  decision about MFT scanning.
- Both add Windows Defender process exclusions with the same sequence: already elevated, run directly; able to
  self-elevate, `TryRunElevated`; otherwise an elevated PowerShell.
- The samples self-elevate through the same provider ([elevation](elevation.md)).

The broker launcher does not use `TryRunElevated`, on purpose: that call waits for the elevated child to exit,
and the broker has to keep running on its pipe. That is not evidence the helper is unused.

**Implementation:**
the Defender sequence is `ElevationUtilities.TryAddDefenderProcessExclusions(processNames, relaunchArguments, elevation = null)`,
one method on the existing type; [elevation](elevation.md#windows-defender-process-exclusions) holds its contract.
The public elevation helper and provider remain the shared consumer API.

**Revisit only if:** one consumer needs elevation behavior the other cannot share.

## Sample-caller audit: helper policy and harness-owned observations

**Decision:**
`InProcessBrokerScan` is a receive-only
record with an explicit internal constructor, a public init-only `Volume` property and no
positional deconstruction. Root validation applies on construction and init.
The Direct `open` sample branches on `FileEntry.IsLastWriteTimeKnown` and prints `<unknown>` for
unknown metadata, preserving the metadata-freshness ruling.

**Reason:** both production consumers call `TryAddDefenderProcessExclusions`, which owns its
60-second elevated-child policy. Their remaining timeout references are test expectations.
The broker harness produces scan observations and consumers inspect them; construction belongs
to the harness and MFTLib's friend tests. Printing an unknown timestamp as a date obscures the
freshness decision the public property exists to support.

**Revisit only if:** a concrete consumer production requirement needs the timeout as a shared
public value, or a consumer test needs to supply a scan observation as input to a supported API.

## Journal retention sizing is reported by the library; growth is a consumer decision

**Decision (API review finding F12):**
`BrokerSession.GrowUsnJournalAsync(volume, target, cancellationToken, allowAboveMaximumRecommendedSize = false)` takes a
`UsnJournalSettings` target and returns `Task<UsnJournalGrowthResult>`.
The library reports the exact journal size that would have retained a lost checkpoint; the consumer owns the
decision to grow. `JournalCheckpointLoss.TryGetGrowthTarget` projects that recorded size and allocation delta,
and `GrowthTargetRefusalReason` is a nullable `JournalGrowthTargetRefusalReason`, non-null only when no target is
available. The reason enum has no success member, following the state-plus-nullable-reason rule below.
`ScriptedBrokerVolumes.GrowUsnJournal` receives the volume, target settings, and `allowAboveMaximumRecommendedSize` flag
and returns `UsnJournalGrowthResult`.

**Reason:** settings already group both sizes, so unpacking them to request growth adds no information.
Consumers must explain refusals without repeating eligibility checks. The reason is derived from the report's
current values, so synthetic reports and `with` copies stay consistent with the projection. Non-trimming losses,
unavailable retention sizes (including overflow), and sizes at or below the recorded maximum can occur in
production. Nonpositive retention sizes and allocation deltas are guards reachable through synthetic reports;
the live checkpoint check rejects nonpositive allocation deltas before producing a report. Refusals prioritize
the cause, absent size, nonpositive size, nonpositive allocation delta, then the recorded maximum. Arithmetic is
unchanged: checkpoint-to-tip span rounded up to the allocation delta, plus one delta. Detection-time sizing
does not decide whether growth is worth it, and a consumer reads fresh settings immediately before requesting it.

**Revisit only if:** the consumers need a different retention calculation or a journal setting not carried by
`UsnJournalSettings`. The proposed reason names are listed in the implementing pull request for owner review.

## The walk fans out across directories with one block writer

**Decision (2026-10-20):** Directory walks use concurrent directory readers and
one block writer. Every walk holds a base permit and borrows only immediately
available extra permits from the process-wide processor-sized budget. Readers
copy every entry's name and metadata into owned directory buffers, handed off through
a bounded waiting queue. The writer commits parent rows before scheduling their
children. Row order between directories is unspecified. With one available
permit the same pipeline runs sequentially. Parallel traversal ships
unconditionally in 0.3.0.

**Reason:** The [single-core cold walk, issue 676](/schoen/MFTLib/issues/676)
records 104.1 seconds for uncached walk-backed discovery versus 13.5 seconds
for git-wizard's parallel walk, a 7.7-times difference exceeding the consumer's
1.5-times bound. Traversal belongs in the producer; git-specific discovery and
pruning policy belong in git-wizard. Walked roots have no journal or live watch,
and rescans replace their blocks, so sequential row order serves no contract.

**Revisit only if:** Representative measurements identify the shared budget or
buffer handoff as the bottleneck, or a concrete consumer requires separately
specified stable ordering. Revisit with evidence and an explicit owner ruling
while preserving bounded work, parent links and worker-drain ownership.

## The walk producer is a product feature, chosen per root

**Decision (API review finding F6):** the directory-walk producer stays public. It is how an index
is built where the MFT is not available: Linux, non-NTFS volumes, and a run without elevation. The producer
choice belongs to each volume, not to the whole open, so one index can hold an MFT-scanned volume beside a
directory-walked one.

**Reason:** the review found no shipping caller and recommended moving the producer into the test package. The
absence of a caller was a gap in the consumers, not the intent: file-wizard documents the producer but exposes
no way to select it, and git-wizard
carries a separate hand-rolled walk.

**Rule:** a volume whose MFT scan fails is `Failed`; it is never rebuilt by a directory walk on the
caller's behalf. The walk runs for a root that asks for it (`WalkOnly`) and, under `Automatic`, only when a fact
known before the scan makes the volume ineligible for the MFT (see "ProducerSelection selects, ProducerKind observes").

**Revisit only if:** both consumers decide against indexing anything but elevated NTFS volumes.

## One cache mode, not two booleans

**Decision (API review finding F15, cache half):** `FileIndexOptions.CacheMode` is a nullable enum with
`Persistent`, `ExistingOnly` and `Disabled`. `Persistent` warm-starts
from the cache directory, scans what is missing and writes blocks back. `ExistingOnly` opens only from existing
blocks and never scans. `Disabled` reads and writes no cache directory; its blocks are private and deleted on
close. `CacheDirectory` is required and nonblank for `Persistent` and `ExistingOnly` and ignored for `Disabled`.
Unset resolves to `Disabled` for a dump source and `Persistent` otherwise.

**Reason:** cache policy is one choice. A single value cannot express the contradiction
of disabling the cache while requiring an open to use only cached blocks.

**Revisit only if:** a fourth way to use the cache appears that is not one of the three.

## A dump source describes its own volume and cache

**Decision (API review finding F10):** a dump source is fully self-describing.
The caller supplies `FileIndexOptions.MftSource`; the source supplies its one
virtual volume (letter, root, serial zero, `ProducerKind.Mft`), which
`FileIndex.OpenAsync` configures on the index. `Root`, `CacheMode` and `CacheDirectory` must be null, and `CacheTag` must
be default. Other values throw `ArgumentException` naming the option; every
non-null cache mode, including `Disabled`, is rejected.
`MftIndexSources.FromLocalVolumes`, `MftIndexSources.FromMftDumpFile` and `MftScanOptions.IncludeFreed`
are public, sample-reached features.

**Reason:** the caller had to restate facts the source already knows (the letter, the dump root, serial zero, an
uncached open), and the library threw when any part of the restatement was off. A setting that can only be right in
one way is not a setting.

**Revisit only if:** a dump gains a legitimate cached form, for example a persisted scan of an image.

## Two key types: VolumeKey and RootKey, one method per lifecycle verb

**Decision (owner ruling 2026-10-27, issue 806; API review findings F7 and F8; updated for issue 829):** two structs name what an index
holds. `VolumeKey` identifies an NTFS volume by one ASCII letter: it normalizes case once, converts implicitly from
`char` and never from `string`, and its default value is invalid. `RootKey` identifies any indexed root, either a
`VolumeKey` or a normalized directory path: it converts implicitly from `VolumeKey`, exposes `IsVolume`,
`TryGetVolume`, `FromDirectory`, `TryParse` and `CompareTo` (volumes by letter before directories by ordinal text), and
has no `Letter`. Directory keys compare under the platform case policy and the default `RootKey` is invalid.
Volume-only APIs take `VolumeKey`: `MFTUtilities.GetVolumePath`, `MftVolume` opens,
`FileIndex.QueryUsnJournalSettings`, `BrokerSession.GrowUsnJournalAsync`, `MftIndexSources.FromMftDumpFile`, every
broker frame, and the journal report `JournalCheckpointLoss.Volume`.
Any-root APIs take or carry `RootKey`: `FileEntry`, `IndexRow`, `IndexRecordKey`, `RootStatus`,
`RootOperationResult`, `IndexScanProgress`, `WatchChange`, `WatchFault`, `CachedBlockFile`, `CacheDirectory.DeleteCached`
and `InspectCached`, and `FileIndexOptions.Root`. Each lifecycle verb of `FileIndex`
(start watching, stop watching, wait for catch-up, rescan) is one method taking a required `CancellationToken` and returning one
`RootOperationResult`, with no overloads; a root that cannot be watched answers `NotApplicable`.
The open derives the volume serial of a walked folder from the volume that contains the path (zero when the platform
does not report one); no public construction of an arbitrary key and serial exists, and test code names a synthetic
volume with `MFTLibTestExtensions.SyntheticVolumeFacts.Apply`. A directory key never reaches raw volume access
directly: internal volume boundaries take `VolumeKey` through `TryGetVolume`, and a directory root on an eligible NTFS
volume is a view of the volume's block (see "A directory root on an NTFS volume is an MFT view of the volume block").

**Reason:** the letter was the key of the whole API with no owner: case rules, parameter types and collection
types differed from member to member, both consumers up-cased what the library returned, and the four verbs had
an uneven set of single, list and all-roots overloads. A bare `IEnumerable<char>` would accept a `string`
("CD" as two roots), which is why the key has its own type. Consumers read `.Letter` from any-root keys at about 55
production sites; with one type each of those is a latent runtime throw on a walked root, with two the compiler finds
every site. Consumers also invented letters and serials for walked folders; the serial of a walked root is the
containing volume's serial or zero, and the library owns that derivation.

**Deferred on purpose:** whether a key may be a label rather than a letter.

**Implementation note:** the default value of either struct is invalid; `Letter`, `ToString` and public key-accepting
operations reject it with `ArgumentException`. Key-bearing record constructors and `Root` and `Volume` init accessors validate it
too. Members carrying a `RootKey` are named `Root` and members carrying a `VolumeKey` are named `Volume`. A directory key whose normalized text exceeds 1,965 UTF-16 code units is rejected by
`RootKey.FromDirectory`, the limit of the key text stored in each cache block (see [index format](index-format.md)).
These choices keep identity and admission in one owner without adding a string conversion.

**Implementation completion:** keys continue through internal volume operations, broker channels and source delegates,
and test adapters. Variables carrying identity are named `root` or `volume`. The native boundary formats the device path from the
volume key. The compiler, public-surface pins and protocol tests enforce the change. **Revisit only if:** a concrete
producer needs a volume key that the ASCII letter cannot represent.

**Vocabulary sweep, issue 806 PR 2 (completed 2026-10-27, owner rulings mftlib-030-closeout links 6 and 9):** Root names anything the index
holds, Volume names NTFS and Windows volume facts, and Drive survives only where a drive letter is meant. Renamed: `DriveBlockStatus`,
`DriveFailure`, `DriveFailureKind`, `DriveOperationOutcome`, `DriveOperationResult`, `DriveState` and `DriveWatchStatus` became the `Root...`
types; every `RootKey`-typed `Drive` member became `Root` and every `VolumeKey`-typed one `Volume` (`JournalCheckpointLoss`,
`WindowsVolume`, the scripted-watch types); `ScriptedDriveWatch` became `ScriptedVolumeWatch`, `ScriptedBrokerVolumes.ScanDrive`
and `WatchDrive` became `ScanVolume` and `WatchVolume`, and the `SyntheticNotifications`
`CreateDrive...` builders became `CreateRoot...`. Internals follow: `DriveBlock` is `RootBlock`, `DriveRuntime` is `VolumeScan` with per-index `IndexView`,
`IIndexDriveWatch` is `IIndexVolumeWatch`, broker channel and scan types are `BrokerVolume...`. `FileIndex.QueryUsnJournalSettings()` takes no
argument and reads the journal of the index's own root volume; a source without live journal settings or a walked folder root refuses with
`InvalidOperationException`. Kept as Drive: `WindowsVolume.DriveType`, the `char` and `string` drive-letter
variables and the samples' command-line drive letters. Routine calls made 2026-10-27 (link 9): `WindowsVolume.Volume` keeps
the rule's name despite the repetition; `JournalCheckpointLossDetection.DriveOpening` is `RootOpening`; `WatchFaultKind.Drive` is `Volume`;
`DriveCaughtUp` is `VolumeCaughtUp`; `TestDriveRoot` is `TestRootDirectory`; `SyntheticDriveHeader` is `SyntheticRootHeader`; `DriveKind` is
`RootKind`; `System.IO.DriveType` stays the BCL type. Consumer migration is plain renaming by file in the pin-bump pull requests.

## Synthetic volume facts support host-owned test opens

**Decision (issue 869):** `MFTLibTestExtensions.SyntheticVolumeFacts.Override(Func<RootKey, string, SyntheticVolumeFactsResult?> reader)`
returns an `IDisposable` process-global scope for tests that cannot transform the options an index host builds internally.
`SyntheticVolumeFacts.AllowOverrides()` is the one-way, idempotent activation a test assembly calls from its module initializer,
matching `JournalIsolation.ForbidLiveJournalReads`; `Override` throws `InvalidOperationException` until it has run in the process,
so the seam cannot leak into production. Activation is in-process and is not inherited by child processes.
`SyntheticVolumeFactsResult` carries the same serial, file-system, locality, volume and volume-root values and defaults as
`SyntheticVolumeFacts.Apply`. Facts applied to an individual options object take precedence over the global reader. A null
reader result reads the platform, and disposing the scope restores platform reads. Nested and overlapping scopes throw
`InvalidOperationException`; repeated disposal is harmless.

**Reason:** file-wizard's `FileWizardTests/TestSupport/CliTestHarness.cs` opens cached roots through `FileIndexHost`, which
builds the options internally. The scoped test-package override removes the test-only `CliServices.ConfigureCachedRoot`
plumbing from file-wizard production code without exposing the internal `VolumeFacts` record.

**Revisit only if:** a consumer needs simultaneous independent volume-facts overrides, or a production feature needs to
supply volume facts rather than a test needing synthetic ones.

## VolumeKey parses volume specs

**Decision (2026-10-19):** `VolumeKey.TryParse(string? text, out VolumeKey result)`
accepts one ASCII letter with an optional colon and an optional final backslash
or slash, ignoring surrounding whitespace and case. Success returns the normalized
key. Null, empty, whitespace, UNC roots, multi-letter tokens, and paths beyond the
root return false and set the out parameter to the invalid default key. Callers
holding a path pass its root; path resolution belongs to the caller.

**Reason:** file-wizard and git-wizard each hand-rolled the same root-spec parser
and compared strings instead of VolumeKey values. `RootKey.TryParse` builds on it: a volume spec parses to the volume case and
any other valid full path to a normalized directory.

**Revisit only if:** a consumer needs path-to-root resolution MFTLib cannot
define portably.

## A boolean that reports state takes the Is prefix

**Decision (API review finding F15, naming half):** a public boolean property that reports state on a
status or result type takes the `Is`, `Has` or `Can` prefix: `RootWatchStatus.IsSupported`, `IsRequested` and
`IsRecoveryStopped`, `RootBlockStatus.IsCapacityExhausted` and
the test package's `PowerShellLaunch.IsElevated`. A boolean option that reads as an instruction takes no prefix
(`CaseSensitive`, `IncludeDeleted`, `IncludeFreed`, `CatchUpOnStart`). `BooleanNamingTests` enforces the rule
by reflection over the compiled MFTLib and MFTLibTestExtensions assemblies, with an explicit allowlist of the option types (`MftScanOptions`,
`SearchQuery` and `ScriptedWatchSource`).

**Reason:** thirteen state flags already took `Is` and six did not, so a reader could not tell a state flag from
an option by its name, and one status record mixed both styles. The framework guideline leaves the prefix
optional, so this is a house rule for consistency, not a correction of an error. The allowlist names types
rather than matching a suffix because `SearchQuery` and `ScriptedWatchSource` do not end in `Options`.

**Revisit only if:** a public type needs a boolean that is neither state nor an instruction.

## One name per concept across the public surface

**Decision (API review finding F16):** a file's last write is `LastWriteTime`, a scan's completion
is `ScanTimestamp`, a journal event's time is `Timestamp`, a byte size is `Size` with no unit suffix, a count
ends in `Count`, and a bound is the property name followed by `Minimum` or `Maximum`. Applied in MFTLib and
MFTLibTestExtensions: `SyntheticRow.LastWriteTime`, `ScanTimestamp` on `SyntheticBlockOptions`,
`SyntheticMftProducer`, `CachedBlockFile.Size`, `IndexScanProgress.WrittenRowCount`
and `ExpectedRowCount`, and `SearchQuery.SizeMinimum` and `SizeMaximum`. A parameter that takes a `RootKey` is
named `root` (or `roots` for a sequence) and one that takes a `VolumeKey` is named `volume`, never `driveLetter`.

**Reason:** the surface named the same concept several ways, so a reader had to learn each type's word for a
last write time, a scan time, a size, a count and a query bound. The test package had dropped the `Utc` suffix
without aligning to the production names, and no record shows the difference was chosen. Names that mirror an
NTFS structure (`UsnJournalSettings` and the test package's `SyntheticJournalWindow.MaximumSize`) are outside
the rule.

**Revisit only if:** a new concept has no existing word, or an NTFS structure's own name conflicts with the rule.

## Raw block-header inspection is internal test support

**Decision:** `SyntheticIndexInspection` and `SyntheticRootHeader` are internal to
`MFTLibTestExtensions`, available to `MFTLib.Tests` through its existing friend-assembly access.
Consumer tests read `index.RootEntry().RecordKey.ProducerKind` for the producer and
`status.Block!.LiveRowCount` for live inventory. `RootBlockStatus.ScanTimestamp` supplies the stored scan time.

**Reason:** the only consumer uses are two git-wizard assertions already answered by the index.
Raw header row counts include unused slots, whereas live row counts express the inventory assertion.
file-wizard has no consumer uses outside its MFTLib submodule.

**Revisit only if:** a consumer test needs a block-header observation the public index cannot answer.

## Source absence is typed; applications own their wording

**Decision (owner ruling 2026-10-19, API review finding F19; updated for issue 844):**
`FileIndexOptions.MftSource` is null when the application has no MFT source.
It is checked last, and only when the open must produce (see "ProducerSelection selects, ProducerKind observes"):
`MftOnly` reports `RootFailureKind.MftUnavailable` with `RootStatus.MftUnavailable = NoMftSource` and a
library-owned, user-readable sentence naming the root, `Automatic` walks and reports the same reason, and a rescan of
an MFT root cannot recover while the source stays null. Warm cache adoption needs no source;
watch start reports `NotApplicable` without recording a request.

**Reason:** the application already knows why it has no source and chooses its
own wording where it displays the failure kind and reason. Real sources come from
`BrokerSession.CreateIndexSource`, `MftIndexSources.FromLocalVolumes`, and
`MftIndexSources.FromMftDumpFile`.

**Revisit only if:** an application needs a structured distinction that the
missing-source reason and its own configuration cannot express.

## A method named Try returns quickly

**Decision (API review finding F23):** `ElevatedEntryPoint.RunBrokerIfRequested(arguments)`
is the broker-mode dispatch method.

**Reason:** the method runs the broker for its whole life when the process was started with the broker flag,
exits the process with code 1 on rejected arguments, and otherwise returns false at once. A `Try` name in .NET
promises a quick attempt that reports failure by returning false, which does not describe a broker run.

**Revisit only if:** the method stops blocking for the broker's lifetime.

## Name of the index scan-progress option, and what stays as it is

**Decision (API review finding F21; updated for issue 829):** `FileIndexOptions.ScanProgress` reports scan
progress samples while a scan runs. `BrokerSession.Connecting`
stays an event. The mix of events, `IProgress` options and the `Diagnostics` callback stays, because each style
follows what it reports.

**Reason:** the option's name identifies the operation it reports.
`BrokerSession.Connecting` stays because git-wizard production
(`GitWizard/Discovery/RepositoryDiscoveryCoordinator.Watch.cs`) and the Watch sample use it.

**Revisit only if:** a consumer stops using `BrokerSession.Connecting`.

## The elevation provider types and the three query methods stay

**Decision (API review findings F11 and F26):** `IElevationProvider`,
the production provider exposed through `ElevationUtilities.DefaultProvider`, and both
`BrokerSession` constructor parameters stay as they are (F11).
`ProducerKind.Walk` and all three query methods `Search`, `Enumerate` and `EnumerateRows` stay (F26). The member
is named `Walk` under the owner ruling of 2026-12-26 recorded in
[ProducerSelection selects, ProducerKind observes](#producerselection-selects-producerkind-observes), because one
thing had two names and "enumerate" had two meanings.

**Reason:** F11 found no defect to correct in the elevation provider shape or the session constructors. For F26,
`EnumerateRows` is a `ref struct` and cannot be used with LINQ or `await`, and `Search` is the only form that
cannot hold a snapshot borrow open, so each of the three serves a caller the others cannot.

**Revisit only if:** `EnumerateRows` stops being a `ref struct`, or a consumer needs elevation behavior the
current provider types cannot express.

## A state enum plus a nullable reason

**Decision (API review finding F14):** a state enum is the field callers branch
on; the reason or error that accompanies it is a nullable property, non-null only when there is something to
report; a reason enum has no "nothing wrong" member. `CachedBlockStatus.Validation` is null unless
`Availability` is `Invalid`, and `BlockValidationResult` has no `Valid`. `RootBlockStatus.CacheLocation` is a
nullable `CacheLocation`, null when the block is not backed by a cache location, and `CacheLocation` has no
`NotApplicable`.

**Reason:** two fields stating one fact can contradict each other, and both consumers branch on the state enum
and only print the reason. Six of the eight state-plus-reason pairs on the public surface already had this
shape: `RootStatus.Failure`, `WatchChange.Fault`, `RootOperationResult.Exception`,
`CachedBlockDeletionResult.FailureMessage`, `IndexScanProgress.Outcome` and `RootWatchStatus.FailureMessage`.

**Revisit only if:** a consumer needs to distinguish "checked and valid" from "not checked" on a row it cannot
already distinguish by the state enum.

## An operation result's live exception is named Exception

**Decision (owner ruling, 2026-12-26, 0.3 public API walk):** `RootOperationResult.Exception` (`Exception?`) holds
the live exception a `Failed` result carries (for a stop, the fault that had ended the watch). `RootStatus.Failure`
(`RootFailure?`) holds the stored kind and message and keeps its name.

**Context (recorded by the implementer, not the owner's words):** two properties named `Failure` had different
types and meanings, and `WatchFault.Exception` already names the same kind of value `Exception`.

## One cache inspection method, documented directory preparation

**Decision (API review finding F20):** `CacheDirectory.InspectCached`
is one public method with optional `IEnumerable<RootKey>? roots = null`
and `Action<CachedBlockRejection>? rejectedFile = null` parameters.
`CacheDirectory.EnsureCreated` stays public and unchanged, with its application
usage documented. `DeleteCached` keeps its rejected-filename callback overload internal.

**Reason:** inspection's two overloads differed only by optional rejection
reporting; one method follows the existing one-method-per-verb rule and supports
both callers directly. file-wizard's `FileWizard/ContentHashSidecar.cs` calls
`EnsureCreated` before writing inside its cache directory, so directory preparation
is a production API readers need to discover. Cached index opens already call it
automatically. No consumer needs rejected filenames from public cache deletion.

**Revisit only if:** a concrete consumer requirement changes these responsibilities,
such as a production need for rejected-filename reporting during deletion.

## No privacy promise: full MFT metadata retention is the default

**Decision (owner ruling 2026-10-26):** MFTLib makes no promise to hide any file's metadata from a
process running as the indexing user. MFT scans offer no subtree-exclusion option, and full metadata
retention is their default. `DirectoryWalkOptions.PrunedDirectoryPaths` and the other directory-walk
pruning rules can skip walk subtrees. These rules are not privacy boundaries. What MFTLib
does do: cached opens and `CacheDirectory.EnsureCreated` give the cache directory an
access list of the current user plus SYSTEM with inheritance removed (owner-only mode on Unix), and
a scan never stores file contents: the cache block and the shared block section hold names and metadata only. The one
read of content is `FileIndex.ReadInlineContentAsync`, which returns the resident bytes of the entries a caller
names and does not consult file permissions
([ruling](#inline-file-content-is-returned-regardless-of-file-permissions)).

**Reason:** a scan reads the raw MFT, through the elevated broker or an elevated process, and that
read applies no per-file access checks. With default retention, the index and its cache file hold
the name, parent folder, attributes, size and timestamps of every file on the volume, including
files the user's account cannot open. At some point the full table is in the consuming process's
memory, where anything able to read that process can read it. Walk pruning is not a privacy
guarantee. An MFT subtree-exclusion option presented as a privacy boundary would be a promise MFTLib
cannot keep.

**Revisit only if:** a consumer asks for MFT subtree exclusion for a reason other than privacy, for
example size.

## Cache deletion reports per-file outcomes through results

**Decision:**
`CacheDirectory.DeleteCached(string cacheDirectoryPath, IEnumerable<RootKey>? roots = null)`
returns each attempted file's outcome and optional failure reason in
`CachedBlockDeletionResult`. The Watch sample prints those results once.
The internal overload additionally accepts `Action<CachedBlockRejection>? rejectedFile`
for non-canonical filenames excluded from the result list.

**Reason:** the success logger duplicates information already in the results.
The Watch sample passed its output writer and then printed the same deletions
from the result list. git-wizard's `GitWizard/MftIndexCacheMaintenance.cs`
and file-wizard's `file-wizard/CliServices.cs` already call deletion without
a logger and consume its returned results. Their call expressions stay as
written when their MFTLib pins are updated and rebuilt.

**Revisit only if:** a concrete consumer needs information that per-file
deletion results cannot express.

## File entries expose their root and keep distinct state questions

**Decision (API review finding F24; updated for issue 829):** `FileEntry.Root` is a
`RootKey` equal to `RecordKey.Root`, with the same default-value and disposal
behavior as the entry's other data properties. `FileIndex.Status` reports the single root's `RootStatus`.
`FileEntry.IsValid` and `IsDisposed` stay separate.

**Reason:** `IndexRow` already exposes `Root`, while both consumers repeatedly
read `FileEntry.RecordKey.Root`. Direct access removes that repeated two-hop
read. The entry's state properties answer different questions: `IsValid` says whether
the handle references a root block, `IsDisposed` says whether that block has
been released, and `IsDeleted` identifies a retained tombstone. A disposed handle
can still be valid; a default handle is neither valid nor disposed.

The Watch sample reads `change.Entry.Root` when printing each change. The getter
throws `InvalidOperationException` for a default entry and
`ObjectDisposedException` after its root block is released. Consumer expression
replacements belong to their pin-bump pull requests.

**Revisit only if:** concrete consumer requirements change root identity or the
distinct meanings of these state questions.

## Hand-out watch events and operation results are library-constructed

**Decision (API review finding F22):** `WatchChange` and
`RootOperationResult` follow the receive-only record rule: explicit internal
constructors, public init-only properties, and no positional `Deconstruct`.
Tests construct them through `SyntheticNotifications.CreateWatchChange`
and `SyntheticNotifications.CreateRootOperationResult` in `MFTLib.TestExtensions`.

**Reason:** the library produces these events and operation verdicts. The
consumer review found no production need to construct them. file-wizard's
snapshot seeding passes the root, `RootWatchStatus`, and nullable fault to
its own merge/presentation method instead of wrapping a snapshot in an event.
Its cache-only host reports its own refusal instead of fabricating a library
result. Forwarding that refusal to `RescanAsync` was rejected because it would
touch the cache file and rewrite the root's failure kind.

Consumer pin-bump pull requests migrate those production callers and replace
synthetic events/results in consumer tests with the factories. The factories
forward to the internal constructors, retaining the same root-key validation.
The public init-only properties and record copy/equality behavior remain.

**Revisit only if:** a concrete consumer production requirement needs the
library to accept an application-constructed event or operation result;
snapshot presentation and application-owned refusals do not establish that need.

## The test package keeps the shapes of the consumer doubles it was hoisted from

**Decision (API review finding F25):** the doubles in `MFTLib.TestExtensions`
follow three shape rules.
Configuration properties are init-only, except a property a test changes while the
double is running, which keeps `set` and says so in its XML summary
(`ScriptedWatchSource.StartFailure` is the only one). Batches of
`SyntheticJournalRecord` are `IReadOnlyList` in every public signature, including
the `ScriptedBrokerVolumes.ReadJournal` and `WatchVolume` delegates. No public type
lists a base type or interface that is not public: `ScriptedWatchSource` and
`ScriptedVolumeWatch` reach the index through an internal adapter instead of
implementing `IIndexWatchSource` and `IIndexVolumeWatch`.

**Reason:** the package was hoisted from consumer test code and kept the accidents of
those originals: some properties settable and others init-only for no reason, array
parameters beside list parameters, and public classes advertising interfaces a
consumer cannot name or implement. A consumer cannot tell a property that is safe to
change mid-run from one that is not unless the shape says so. `TestPackageSurfaceTests`
pins the third rule, with a negative control over an internal interface.

**Revisit only if:** a consumer test needs to change a currently init-only double
property while the double runs; that property then keeps `set` with a summary saying why.

## The four consumer-unused test doubles stay public in MFTLibTestExtensions

**Decision (owner, 2026-12-09, [issue 1370](/schoen/MFTLib/issues/1370)):** `DefenderExclusionIsolation.ScriptPowerShell`,
`ScriptedPowerShell`, `PowerShellLaunch` and `ScriptedVolumeWatch` stay public in `MFTLibTestExtensions`. Neither
file-wizard nor git-wizard references them today, and they do not move into `MFTLib.Tests`.

**Reason:** a consumer may want them. They are documented test-package doubles ([architecture](architecture.md),
[broker testing](broker-testing.md)) that MFTLib's own tests use, and the shape rules above cover how they look, not
whether they exist.

**Revisit only if:** the package's public surface is narrowed for a reason that applies to every test double, not to these four.

## The broker session ends only when the broker ends

**Decision (API review finding F1):**
`BrokerSession.Ended` is the one member that reports a broker end. It completes once, shortly after the launched
process ends, with the end reason, and never at disposal. A session that never launched, or that is disposed while
its process is alive, never completes it. A caller that wants a flag reads
`Ended.IsCompleted`. A process end that completed before disposal began is still published.
`CreateIndexSource` and `GrowUsnJournalAsync` report `InvalidOperationException` naming the reason after
the process ends, or `ObjectDisposedException` after disposal. A scan or watch start that tries to
connect through an existing source after disposal fails with `ObjectDisposedException` at the connection;
`FileIndex` reports it as a producer failure for scans or a failed operation result for watch starts.
See [broker lifetime](broker-lifetime.md) for the scan and watch reporting details.

**Reason:** consumers must distinguish broker death from their own disposal. One task
with one meaning supplies both notification and a completion flag without observer lag.

**Revisit only if:** a consumer needs to await its own session's disposal through the same task.

## One failure value and a nullable block on RootStatus

**Decision (API review finding F2; updated for issue 829):**
`RootStatus.Failure` is a `RootFailure` (`Kind`, non-null `Message`), non-null exactly when the root is
`Failed`, or `Ready` retaining a block after a failed `RescanAsync` or a failed catch-up retry scan during
`OpenAsync` (kind `ProducerFailed`, the producer's message). A successful scan publication clears it and an
`Offline` root has none. `RootStatus.Block` is null unless `State` is `Ready`.
`RootFailureKind` contains failure reasons and `BlockOrigin` identifies an actual origin;
absence is represented by the nullable containing value. A failure message is required
where it is produced; there is no empty-string fallback.

**Reason:** "did this root fail, and why" took three fields whose combinations were not independent: a `Ready`
root could carry a rescan failure message with kind `None`. A blockless root exposed a block of zeros that
git-wizard detected by testing `ScanTimestamp == default`, and both consumers recombined the fields with their own
fallback text. This is the first instance of the state-plus-nullable-reason rule above.

**Revisit only if:** a consumer needs a failure that is not tied to one root.

## One watch snapshot type, named for what it holds

**Decision (API review finding F3; updated for issue 829):**
the enum is `WatchState`; its members `NotStarted`, `Recovering` and `Faulted`
describe the watch lifecycle, and `RootWatchStatus.State` is its property. `FileIndex.WatchChanged` is an
`Action<WatchChange>`; `WatchChange` carries `RootKey Root`, the same
`RootWatchStatus` snapshot that `RootStatus.Watch` reports (`Watch`), and the optional `Fault`. One builder produces
the snapshot for both `Status` and the event, so they cannot diverge.

**Reason:** snapshots and events report the same state and version, so consumers can seed
their history without converting between shapes. Names distinguish the snapshot, event and enum.

**Revisit only if:** an event needs data that the snapshot does not carry.

## MftScanOptions configures every MFT scan

**Decision (API review finding F4):**
`MftScanOptions` configures every MFT scan: broker-backed through
`BrokerSession.CreateIndexSource(scanOptions)` and in-process through `MftIndexSources.FromLocalVolumes(scanOptions)`.
It holds `IncludeFreed`, the one setting that exists only for an MFT scan.

**Reason:** scan options apply independently of the transport, and freed records exist only in the MFT.

**Revisit only if:** a scan setting applies to one transport only.

## Every MFT index stores every name

**Decision (2026-10-27, owner rulings 3 and 4 of MFTLib issue 844):** every MFT index stores the whole volume
with every name. `FileIndexOptions.RetainedFileNames` and the test package's
`InProcessBrokerScan.RetainedFileNames` are deleted, along with the broker's retained-name payload, the
producer filters and the Watch sample's retention flags. Every producer writes every eligible record.
`MftScanOptions.IncludeFreed` remains an independent scan choice, and directory-walk pruning is unchanged.
This supersedes "Retention is an index option applied by every producer".

**Reason:** retention existed only to shrink a block, and a name filter prevents all indexes on one volume
from sharing one scan. Format 8's deduplicated, dual-width name encoding makes the all-names design smaller:
the measured volumes total 2,527 MB against 3,310 MB for today's filtered layout. There is no longer a
storage reason to discard names.

**Revisit only if:** a future format cannot provide whole-volume sharing without discarding names.

## The directory walk prunes declaratively and records pruned directories

**Decision (amended 2026-10-27, owner ruling on [issue 835](/schoen/MFTLib/issues/835), mftlib-030-closeout link 8):**
`FileIndexOptions.DirectoryWalk` is a `DirectoryWalkOptions` record, defaulting to `new()`, with
five rules: `PrunedDirectoryNames`, `PrunedDirectoryNamePatterns`, `PrunedDirectoryPaths`, `PrunedDirectoryAttributes` and
`PruneDotDirectories`. A pruned directory is written as a row, like `find -prune`, but its children are not
enumerated. The walk's root directory is never pruned. On directory walks, the exact-name and path pruning rules use
one root comparison: ignoring case on Windows, ordinal elsewhere. `PrunedDirectoryNamePatterns` is an
`IReadOnlyCollection<Regex>` defaulting to `[]`: each `Regex` carries its own `RegexOptions` and match timeout (for example
`new Regex(@"^\.git$", RegexOptions.IgnoreCase)`) rather than using the root comparison, and a directory whose name matches
any pattern is pruned the same way. `PrunedDirectoryNames` stays as the exact-name hash lookup. Each pattern's `ToString()`
and `RegexOptions` (without `MatchTimeout`) are written into the walk `ScanShape` in a canonical order, so changing a
pattern or its options discards the block and cold-scans. Paths match a directory whose full path
equals them after `Path.GetFullPath` and
`Path.TrimEndingDirectorySeparator`, so a path outside a root's directory has no effect on it. Hidden and system
entries stay included unless a rule prunes them, and reparse points stay recorded and never entered. MFT volumes
ignore the record, including `PrunedDirectoryNamePatterns`. `FileIndex.OpenAsync` rejects a null record or collection, a null pattern element, a blank or separator-containing
name, a path that is not fully qualified, and `Directory` or `ReparsePoint` in the attribute mask with
`ArgumentException` before any side effect. `PruneDotDirectories` is an instruction, so `BooleanNamingTests`
allowlists the type.

**Reason:** a delegate predicate over name, attributes, depth and path was rejected for two reasons. The
library cannot fingerprint a delegate, so every consumer would hand-version its cache tag again. A predicate also invites consumer logic into
the walk, such as git's bare-repository test, which stays in git-wizard. The initial four rules could not prune a name
case-insensitively on a Unix root because `PrunedDirectoryNames` uses the ordinal root comparison off Windows, forcing
git-wizard ([git-wizard issue 441](/schoen/git-wizard/issues/441)) to list all eight case spellings of `.git` to prune `.GIT` on
a case-insensitive Unix mount. Wildcards (`FileSystemName.MatchesSimpleExpression`) were rejected because they have no character
classes and their case option is per call, not per pattern. Adding `PrunedDirectoryNamePatterns` gives each rule its own
`RegexOptions` while keeping the rule set fingerprintable in `ScanShape`, and recording the pruned directory keeps a marker
row such as `.git` while skipping its contents.

**Reaffirmed (2026-12-26, owner, 0.3 public API walk):** `PrunedDirectoryNames` stays, and `SampleProgram.Watch`
sets it (`--prune-name`), so the caller gate names a real caller instead of an exemption. For a fixed list of exact
directory names the name list is hard to get wrong, while the equivalent `PrunedDirectoryNamePatterns` needs anchors
and `Regex.Escape` (an unanchored or unescaped pattern silently prunes the wrong directories) and makes the platform
case rule the caller's job. Deleting the property because no consumer or sample set it was rejected.

**Revisit only if:** a consumer needs a pruning rule that none of the five can express.

## The library owns scan-shape identity

**Decision:** block format 6 stores a 64-bit scan shape at header offset 112: the first eight bytes of SHA-256
over the canonical encoding of the options that shaped the rows, per producer (`docs/index-format.md`). Warm
start compares it after the cache tag; a mismatch records `BlockValidationResult.WrongScanShape`, deletes the
block under its owner lock and cold-scans, and a cache-only open leaves the block in place and fails with
`RootFailureKind.CacheIdentityMismatch`, the kind both identity mismatches report. `CacheTag` carries only
meaning the consumer owns. The shape has no public accessor, and `CacheDirectory.InspectCached` does not report
it. `MftIndexSource` carries its producer's `IncludeFreed` flag internally so the index can compute the MFT shape.

**Reason:** a consumer cannot hand-version a user-editable exclusion list. Every consumer reacts to a tag
mismatch and a shape mismatch the same way, by rebuilding, so one failure kind covers both.

**Revisit only if:** a consumer must react differently to a shape mismatch than to a tag mismatch.

## A cache-only open never deletes a block

**Decision:** `CacheMode.ExistingOnly` treats every warm-start rejection (format, volume serial, producer
kind, root directory, cache tag, scan shape) as a refusal: the root fails with `CacheDeclined` or
`CacheIdentityMismatch` and the file stays in place, unchanged. Only a writing open (`Persistent`, or a
`RescanAsync`) deletes or replaces a rejected canonical block, because only it has a scan to put in its place.

**Reason:** a cache-only open has nothing to replace a rejected block with, so deleting it only destroys a
block another index or a later open under the matching options could still adopt. A reader such as the
Benchmark, which inspects a slot and opens it later, could otherwise delete a block another process published in
between. The rule makes the cache-only open itself non-destructive instead of asking each reader to hold the slot
lock across inspection and adoption.

**Revisit only if:** a consumer needs a cache-only open to clear rejected blocks; `CacheDirectory.DeleteCached`
already does that explicitly.

## SearchQuery takes a name pattern and match mode, with init-only filters

**Decision:** `SearchQuery` is a non-positional record. Its constructor takes a nullable name pattern and
an optional match mode (substring by default). Set additional filters with an object initializer, or use
`with` to derive a query. `Subtree` remains a `FileEntry?` for all three query forms.

**Reason:** adding a filter should not change the constructor signature or require positional deconstruction.

## Search bounds are named for what they compare, and say what they exclude

**Decision (API review finding F5):**
`SearchQuery.LastWriteTimeMinimum` and `SearchQuery.LastWriteTimeMaximum` are
inclusive bounds on `FileEntry.LastWriteTime`, which is UTC. The raw ticks of the
supplied `DateTime` are compared with no `DateTime.Kind` conversion, so the caller
supplies a UTC value. A time bound excludes rows whose last-write time is unknown.
`SearchQuery.SizeMinimum` and `SearchQuery.SizeMaximum` are inclusive size bounds;
either excludes a row whose size is unknown even when its stored size satisfies
the comparison. `SearchQuery.Subtree` restricts the result to the subtree below
an entry, the entry included. `SearchQuery.IsDirectory` is true for directories
only, false for files only, and null for no filter.

**Reason:** bound names identify the compared property and make their inclusive
meaning explicit. Size filtering also excludes unknown observations: a
`SearchQuery.SizeMinimum` value of `long.MinValue` drops unknown sizes. The
directory and subtree options identify their selection directly. The owner
retained `SearchQuery.CaseSensitive`, the time bounds, `SearchQuery.SizeMaximum`,
and `SearchQuery.IncludeDeleted`; the Direct sample exercises them.

**Revisit only if:** a consumer needs an exclusive bound or a size filter that keeps unknown sizes.

## Public XML comments name public members, and RootEntry says why it refused

**Decision (API review findings F17 and F18; updated for issue 829):**
a public XML comment refers only to public members and states the contract the code has. `MftIndexSource` names
`BrokerSession.CreateIndexSource` and `MftIndexSources`, `JournalCheckpointLoss.SizeThatWouldHaveRetained` states that
the library reports the size and the consumer owns the growth decision, and
`BrokerDiagnostics` documents the public diagnostics configuration. A broker failure
does not fall back to a direct scan. `FileIndex.RootEntry(CancellationToken = default)` documents its
`InvalidOperationException`, `Find` documents that null means no entry, and `Search` and `Enumerate` document
`ArgumentNullException` for a null query. `FileIndex.RootEntry` throws `InvalidOperationException` with `"Root X has no block (state: Offline)."` (the root's current `RootState`) when the root has no block.

**Reason:** a reader following public documentation landed on types they cannot see, and a root configured in `FileIndexOptions.Root` that settled `Offline` or `Failed` needs a state-bearing refusal message. Both git-wizard `RootEntry` call sites can meet such a root.

**Revisit only if:** `RootEntry` gains a non-throwing form for a root without a block.

## A volume scan's pump owns fault attribution

**Decision:** `IIndexVolumeWatch` supplies a read stream and asynchronous disposal; it carries no
`Volume`. `FileIndex` attributes batches and faults to the `VolumeScan` that started the pump, and
`VolumeWatchFaultException` carries only a message and optional inner exception to classify a
`WatchFaultKind.Volume` fault. Consumers read `WatchFault.Root`. Scan faults reach every attached
view, each copy naming that view's root; subscriber faults stay on the view whose handler threw.

**Reason:** the pump owns the authoritative volume and MFTLib issue 844 ruling 5 shares that stream across views.
Recipient ownership belongs to those views rather than to another volume field on the handle or exception.

**Revisit only if:** one watch stream can represent several independently owned volume scans.

## Windows volume discovery reports every volume with an MFT verdict

**Decision (owner, 2026-10-16; record 2026-10-18; updated for issues 829 and 844):** `WindowsVolume.EnumerateAll()` returns every
root from `DriveInfo.GetDrives()` as `IReadOnlyList<WindowsVolume>`. `WindowsVolume` is a public sealed record
of `VolumeKey Volume`, `string RootDirectory`, `DriveType DriveType`, `bool IsReady`, `string? Format`,
`bool IsIndexable` and `string? Reason`. `IsIndexable` is the predicate `ProducerSelection.Automatic` uses to pick the
MFT, with a source assumed present: ready fixed or removable NTFS volumes are indexable (owner answer 2 of issue 844,
so a USB disk with NTFS is); NTFS compares with `StringComparison.OrdinalIgnoreCase`. `Reason` stays for display:
`not ready`, `network`, `optical`, `other drive type`, `not NTFS (<format>)`. Readiness and format are read for fixed
and removable roots only; other drive types are classified by type alone. A per-root `IOException`,
`UnauthorizedAccessException` or `SecurityException` means `not ready`. Free-space and size stay consumer-side.

**Reason:** Watch and file-wizard each carried a diverging copy of "ready, fixed, NTFS"; the library
owns the policy once. A consumer that wants the ready non-NTFS volumes (the directory-walk candidates)
branches on `DriveType`, `IsReady` and `Format` instead of parsing the reason text.

**Revisit only if:** a consumer needs a different selectable discovery policy.

## Capacity exhaustion names the state; growth is the remedy

**Decision (owner, 2026-11-15; MFTLib issue 953):** a journal change that does not fit pauses the watch before that change, copies the block into a larger replacement whose posting base is rebuilt, publishes it under the same root block identity, and applies the change; nothing is lost and nothing rescans. `CapacityExhausted` and `IsCapacityExhausted` keep their names and now mean a change could not be stored because growth could not make room (a clamp, an I/O failure or an out-of-range record); `WatchFaultKind.CapacityExhausted` notifies requesting views once per lineage and is not a watch failure. A consumer may call `RescanAsync`. **Reason:** a silent drop under a Ready, caught-up root is the worst failure an index can have, and growth costs a sub-second pause on real volumes. **Revisit only if:** a region reaches its clamp on a real volume.

## The public-surface pin stays bespoke

**Decision (2026-10-16):** retain the bespoke public-surface pin; do not add PublicApiGenerator or PublicApiAnalyzers. **Reason:** the caller gate needs the bespoke metadata reader anyway; another library adds a second IL reader and a third-party dependency. **Revisit only if:** the caller gate no longer needs that reader and one replacement can cover both contracts.

## Block completion uses an internal TimeProvider

**Decision (2026-10-16):** producers and section writers take an internal `TimeProvider`; the walk uses internal `FileIndexOptions.TimeProvider`, defaulting to `TimeProvider.System`. Tests reach the option through internal `MFTLibTestExtensions` forwarding. Completion stores `GetUtcNow().UtcDateTime` after production. **Reason:** one clock abstraction makes completion deterministic without public configuration. **Revisit only if:** a consumer production requirement needs clock configuration.

## Origin, cache location and journal position have distinct names

**Decision:** `RootBlockStatus.Origin` uses `BlockOrigin`; `CacheLocation` uses nullable `CacheLocation`. Synthetic journal records use `Usn`, with `FirstUsn` and `NextUsn` for bounds.
**Reason:** provenance, cache backing and journal position each need one vocabulary; data-supplier types keep Source/Sources and row positions keep slot terminology.
**Revisit only if:** a concrete consumer needs a distinct concept these names cannot express.

## Live watch is MFT-only in 0.3.0; walked roots refresh when asked

**Decision (2026-10-20):** in MFTLib 0.3.0, live watch is an MFT-only feature. Directory-walk
roots report `RootWatchStatus.IsSupported` false. Their list is as old as `RootBlockStatus.ScanTimestamp`
until the consumer calls `FileIndex.RescanAsync`. Live watch for walk roots is deferred to 0.4.0.

**Update (owner ruling 2026-12-17):** file-wizard shows the scan age of a walked root and the user starts the
rescan; no walk starts by itself. This replaces the earlier rescan-by-age contract.

**Reason:** neither consumer needs it for 0.3.0: file-wizard rescans on request, and git-wizard keeps its own
Linux fanotify watch. The draft design (issue comment 129571) also still has an unsolved Windows problem:
`FileSystemWatcher` cannot prune, so heavy `.git` and `node_modules` activity overflows its buffer and turns
overflow-then-rescan into a rescan loop.

**Update (owner ruling 2026-11-06):** the 0.4.0 work is the FastFileIndex epic, issue 913: `FileIndex` is
hoisted into its own package behind a public backend contract, and every backend's live watch arrives through
that contract. A standalone walked-root watch inside the current assembly was dropped as a half-measure, so
issue 675 is closed as superseded; the Windows directory-walk watch is issue 922 and Linux is issue 919.

**Revisit only if:** the 0.4.0 plan changes shape.

## The producer seam stays internal in 0.3.0; the public backend contract is 0.4.0

**Decision (2026-12-05):** issue 914 (a public backend contract) is a 0.4.0 item. In 0.3.0 the producer seam
stays internal: no public backend type, no opaque watch cursor, no filesystem-neutral change stream and no
per-root backend list. `ProducerSelection`, `FileIndexOptions.MftSource`, `ProducerKind` and the
MFT-unavailable and checkpoint-loss status members keep the names and meaning ruled above. The one 0.3.0
change is internal: each resolved root carries one `RootKind` (live volume, directory walk or dump) in place of
the former producer-plus-dump-flag pair that call sites combined by hand.

**Reason:** NTFS is the only filesystem, so a public contract would be designed against one implementation and
would likely be wrong for the FSEvents (event id plus volume identity) and fanotify (no history) backends the
0.4.0 plan names. The three producers are a closed set in one assembly and only one of them can be watched.

**Revisit only if:** a second filesystem backend is designed in 0.4.0.

## Windows-only annotations sit on the member that reaches Windows

**Decision (2026-10-26; updated for issue 829):** `[SupportedOSPlatform("windows")]` sits on the narrowest member that reaches a
Windows-only API (a Windows P/Invoke, WMI, a named memory-mapped section, a Windows access-control list, UAC
elevation), never on a whole type or assembly. Platform-neutral logic and test seams carry no annotation.
A public Windows-only member whose behavior wraps logic is a one-line entry point over an internal
platform-neutral member that tests call on every platform: `BrokerLauncher.Launch` over `StartElevated`,
`WindowsVolume.EnumerateAll` over `ReadVolumeVerdicts`, `FileIndex.QueryUsnJournalSettings` over
`ReadUsnJournalSettings`, and both launcher `BrokerSession` constructors over an internal constructor that takes
the block section factory (production passes the Windows-only named-section factory). Internal members that
guard with `OperatingSystem.IsWindows()` and throw `PlatformNotSupportedException` off Windows, such as
`UsnJournalSettingsQuery.Query`, stay unannotated so their refusal is testable on Linux.

**Reason:** a type- or assembly-wide annotation forced cross-platform tests (broker, index and Benchmark logic
run on Linux through faked OS calls) to claim Windows-only to compile, which MSTest's MSTEST0084 flags. Suppressing
MSTEST0084 or CA1416 hides the mismatch instead of fixing the description of the API (issue 743).

**Revisit only if:** a public member's platform-neutral logic is needed by a consumer on Linux, which would
make the internal member a public one.

## Journal application is asynchronous end to end

**Decision (2026-10-26, issue 700):** `MFTLibTestExtensions.FileIndexTestAccess.ApplyJournalEntriesAsync` replaces
the synchronous `ApplyJournalEntries` and returns `Task<IReadOnlyList<FileChange>>`. It takes no cancellation
token: a direct apply has no stop of its own. Internally every journal apply awaits the volume's write gate; the
watch pump passes its stop token, so a stop that arrives while a batch waits for the gate ends the pump as a stop
and leaves the batch unapplied.

**Reason:** the only production caller of journal application is the async watch pump. The synchronous signature
made a thread-pool thread block on the same `SemaphoreSlim` the commit path awaits, and a stop could not end that
wait (JetBrains MethodSupportsCancellation, issue 700). The test-package forwarder was the one public face of the
synchronous shape.

**Revisit only if:** a consumer needs to apply journal entries from a context that cannot await.

## The Watch sample keeps every cached block in one cache folder

**Decision (2026-10-26; updated for issue 829):**
(B3) The Watch sample keeps every root's cached block in the one cache directory. Its per-policy
subfolders, the retention fingerprint behind them and the `cache` verb's per-folder loop are deleted;
the library's scan-shape comparison rebuilds a block when row-shaping flags change.
(B7) `BrokerSession(launchBroker, connectTimeout)` stays public because a future consumer may set its own
wait. The Watch sample passes `--connect-timeout <seconds>` to it, which replaces the constructor's
exemption in `PublicMemberCallerTests`.

**Reason:** the library already compares the scan shape, so a consumer-side folder per policy duplicated a
library responsibility and left stale folders behind. The connect timeout is a real operator choice
that a sample can show.

**Revisit only if:** a consumer needs the cache split by policy outside the library's scan-shape
comparison, or the connect timeout stops being a consumer setting.

## Block Generation is a per-volume-block change version

**Decision (2026-10-26, owner ruling B8):** the block header's `Generation` stays and is exposed as
`RootBlockStatus.Generation` (`ulong`). It is identical on every view of one scan and strictly increases on every applied journal
mutation batch and on every rescan: a replacement block starts at the superseded block's value plus one, a warm
start adopts the cached block's value, and a cold scan with no previous block starts at 1. It is comparable only
while a consumer holds any index of that scan. A new scan after the last detach adopts the cached value; a deleted
cache or another process can restart it, so a consumer remembers the last value it saw and compares for inequality.

**Reason:** MFTLib issue 844 ruling 5 makes generation a fact of shared storage, so every view must report the same
change version. file-wizard `FileWizardUI.Logic/DuplicateNameCounter.cs` uses it to skip a
duplicate-name recount when no root's Generation changed.

**Revisit only if:** a consumer needs change versions that survive a deleted cache or span processes.

## FileEntry.Children stays, with the Direct sample as its caller

**Decision (2026-10-26, issue 759):** `FileEntry.Children` stays as the supported direct-child navigation primitive.
`SampleProgram.Direct` calls it from its `children` verb, which lists one directory's direct children (the root directory
without `--path`), and `PublicMemberCallerTests` sees that sample caller instead of a reasoned exemption.

**Reason:** the member is the natural answer to "what is directly inside this directory"; the `tree` verb groups one
streaming pass by parent because it walks many directories, which `Children` (a whole-root scan per call) does not
suit. The earlier exemption named a consumer file that no longer calls it, so the caller gate was satisfied by a
stale reason.

**Revisit only if:** the children table becomes a precomputed structure and the sample's `children` verb no longer
exercises the member.

## WindowsVolume.Reason stays as display-only text

**Decision (2026-10-26, issue 759):** `WindowsVolume.Reason` stays. It is display text that consumers show and never
parse; its XML documentation says it is not a stable format. Consumers branch on `DriveType`, `IsReady`, `Format` and
`IsIndexable`. The caller of record is the Watch sample, `SampleProgram.Watch/SampleHost.Drives.cs`, which prints it.

**Reason:** the strings explain a skipped root to a person; the typed members already carry the facts a program
needs, so a second machine-readable channel would duplicate them.

**Revisit only if:** a consumer needs a skip classification the typed members cannot express.

## The Direct sample's largest and duplicate-names verbs stay as heavy-scan demos

**Decision (2026-10-26, issue 759):** `SampleProgram.Direct`'s `largest` and `duplicate-names` verbs stay. They are
deliberate heavy-scan demonstrations of row-level algorithms built over the public row enumeration.

**Reason:** they show a consumer how to run a bounded-memory whole-root pass (a size heap, a hash sieve) without
materializing entries, which no lighter verb demonstrates.

**Revisit only if:** the row enumeration they exercise is covered by another sample verb.

## The Defender exclusion script is passed with -Command, not through a pinned temporary file

**Decision (2026-10-26, owner ruling B9):** the Defender exclusion launch passes its script to Windows PowerShell as
`-NoProfile -NonInteractive -Command <script>`. The temporary `.ps1` file and its pinning (held handle, file-id check,
wildcard-path refusal, no delete by path) are removed. A plain `-Command` with the same script, run unelevated on the
owner's machine on 2026-10-26, raised no Defender detection (the earlier `-EncodedCommand` launch had raised
`Trojan:Win32/Commando.A!ml`); the owner ruled that a file would need only a diff check and that none is needed.

**Reason:** the pinning defended against a same-user file swap that was never observed, with far more code than the
two-line script it protected. A process already running as the user can interfere with this step (it can edit the
user's own Defender-adjacent settings, PATH or the launching process itself), and MFTLib does not try to prevent it.

**Revisit only if:** Defender flags the `-Command` launch, in which case the script returns to a temporary file checked
by comparing its bytes with the bytes written immediately before launch.

## The native synthetic MFT generators stay in the shipped DLL

**Decision (2026-10-26, owner ruling B10):** the native generators in `MFTLibNative/mft/mft_synthetic.cpp` (bulk,
`GenerateSyntheticMftSizedUtf8`) and `mft_synthetic.fixture.cpp` (24-record fixture, `GenerateFixtureMftUtf8`) stay in
the shipped DLL. `Benchmark native-timings --synthetic` calls the bulk generator through `MftVolume.GenerateSyntheticMFT`;
Benchmark's managed copy of it is deleted. `MFTLib.Tests/TestSupport/MftDumpFixture.cs` stays.

**Reason:** the bulk generator produces realistic input (4096-byte records, extension records, non-resident data,
millions of records, written by several threads) that a managed copy would reproduce less well. The 24-record fixture
drives the parser edge-case tests on Windows and Linux. The shipped DLL is the tested DLL, as with the native test hooks.
`MftDumpFixture` stays because it builds exact records for single-field corruption tests, which a bulk generator cannot do.

**Revisit only if:** a generator stops being used by any test or by Benchmark. A proposal to remove the generators on the
grounds that test code ships in the release DLL does not reopen this ruling.

## Pruning uses the root comparison

**Decision (2026-10-26, owner ruling B11):** directory-walk pruning uses the root comparison. The directory
walk ignores case on Windows and is ordinal elsewhere for exact pruned names and pruned paths
(`PrunedDirectoryNamePatterns` uses each `Regex` instance's own `RegexOptions`). The format version moved to
6, so blocks shaped under the previous comparison are discarded.

**Reason:** one rule matches what the file system itself treats as the same name.

**Revisit only if:** a source needs a comparison other than its file system's own name equality.

## Failure text is Message or FailureMessage, and TryParse results are named result

**Decision (owner ruling B12, 2026-10-26):** an object that is a failure names its human-readable text `Message`, as
`Exception.Message` and `RootFailure.Message` do. An object that may carry a failure names it `FailureMessage`, as
`RootWatchStatus.FailureMessage` does. `CachedBlockRejection.Reason` is therefore `Message` and
`CachedBlockDeletionResult.FailureReason` is `FailureMessage`. `WindowsVolume.Reason` stays: it explains why a volume
is skipped and is not a failure (B2). `VolumeKey.TryParse(string? text, out VolumeKey result)` names its out parameter
`result`, as `int.TryParse`, `Guid.TryParse` and `IParsable<T>.TryParse` do.

**Reason:** matching the platform's conventions means consumers need not learn per-type names for the same idea.

**Revisit only if:** the platform's own convention for failure text or `TryParse` parameters changes.

## The broker body is an internal test seam

**Decision (owner ruling, 2026-10-27, issue 802):** the broker body is an internal test seam, not a consumer extension point. `IElevatedEntryRunner` is deleted; the internal `ElevatedEntryPoint.RunBrokerIfRequested` overload accepts an `Action<string?>` broker-body delegate, while the public one-argument `ElevatedEntryPoint.RunBrokerIfRequested(string[] arguments)` overload stays unchanged and dispatches to `new DefaultElevatedEntryRunner().RunBroker`.

**Reason:** the single-method interface had one production implementation and existed only so unit tests could substitute the broker body without spawning an elevated process. A consumer that wants its elevated child process to perform application-owned work uses `IElevationProvider` with its own relaunch flags rather than replacing the broker body, and any future tunable of the broker run (such as connect timeout or clock) belongs on a public options parameter on `RunBrokerIfRequested`, not a replaceable body.

**Revisit only if:** a consumer needs a public options parameter on `RunBrokerIfRequested` to tune broker-session execution.

## In-place cache-tag mutation lives in the synthetic block editor

**Decision (owner ruling, 2026-10-27, [issue 801](/schoen/MFTLib/issues/801), [recorded resolution](/schoen/MFTLib/issues/801#issuecomment-144621)):** `BlockWriter.SetCacheTag` is deleted. Production consumers configure cache identity through `FileIndexOptions.CacheTag`, which is written at block creation and on every replacement rescan. No public retag-in-place operation is added to `CacheDirectory` or the samples. `SyntheticBlockEditor.SetCacheTag` keeps its public signature and behavior, writing `CacheTagFourCc` and `CacheTagVersion` directly to the header under a `_block.TakeAccess()` scope.

**Reason:** normal production sets the cache tag fields at block creation (`BlockFile.Create`); the internal writer method had no production caller and existed only so the test package's synthetic editor could rewrite a tag on an existing block.

**Revisit only if:** a concrete production consumer requirement needs in-place cache-tag mutation outside block creation and replacement rescans.

## GrowUsnJournal exposes a soft recommended cap with clamping, override, and classified outcomes

**Decision (owner rulings, 2026-11-10, [file-wizard issue 895](/schoen/file-wizard/issues/895) and [issue 936](/schoen/MFTLib/issues/936); broker name validation from 2026-10-27, [issue 778](/schoen/MFTLib/issues/778)):**
`UsnJournalSettings.QueryMaximumRecommendedSize(VolumeKey volume)` queries the maximum recommended journal size for a volume without
requiring elevation: the smaller of 4 GiB (`4,294,967,296` bytes) and 5% of the volume's total size (`totalBytes / 20`,
rounded down to a multiple of 1 MiB, `1,048,576` bytes), read at request time through `GetDiskSpaceInformationW`
(`ActualTotalAllocationUnits * SectorsPerAllocationUnit * BytesPerSector`) with no caching and ignoring caller quota or
free-space fields. A volume whose 1 MiB-aligned cap rounds down to zero throws `InvalidOperationException`. One policy
implementation (`UsnJournalVolume.QueryMaximumRecommendedSize`) serves both the public query and `UsnJournalVolume.GrowUsnJournal`.
`BrokerSession.GrowUsnJournalAsync(volume, target, cancellationToken, allowAboveMaximumRecommendedSize = false)` carries the
explicit `allowAboveMaximumRecommendedSize` override flag on the `GrowUsnJournal` control frame and returns a
`UsnJournalGrowthResult` (`Outcome`, `RequestedMaximumSize`, `MaximumRecommendedSize`, `JournalSettings`) on the
`UsnJournalGrowthResult` reply frame. The recommended cap is a soft safety rail: without `allowAboveMaximumRecommendedSize`, a requested
`MaximumSize` above `MaximumRecommendedSize` is clamped to `MaximumRecommendedSize` and reported as
`UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended`; with `allowAboveMaximumRecommendedSize: true`, a request above the cap
is applied in full and reported as `UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride`; a request at or below the
cap is applied and reported as `UsnJournalGrowthOutcome.GrewAsRequested`. The size asked of Windows is that
target (after clamping when not overridden) rounded up to a multiple of 1 MiB, which never passes the cap;
`RequestedMaximumSize` stays the caller's own number, and an override with no such multiple inside a signed 64-bit
value is refused. When the effective target maximum
(after clamping when not overridden) is already at or below the volume's current `MaximumSize`, no
`FSCTL_CREATE_USN_JOURNAL` control request is sent and the call returns
`UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget` with the current settings. After `FSCTL_CREATE_USN_JOURNAL` succeeds,
`GrowUsnJournal` reads the settings back: if the read-back `MaximumSize` is not greater than the pre-call `MaximumSize`,
it returns `UsnJournalGrowthOutcome.Unchanged`; if it grew but is below the size asked of Windows, it returns
`UsnJournalGrowthOutcome.GrewLessThanRequested`; otherwise it keeps the
`GrewAsRequested`, `GrewClampedToMaximumRecommended`, or `GrewAboveMaximumRecommendedByOverride` classification.
`JournalSettings` holds what the volume kept. Nonpositive sizes and Windows errors throw.
`JournalCheckpointLoss.TryGetGrowthTarget` continues to report the uncapped retention size that would have kept the
checkpoint. Broker channel pipe names must match `mft-` plus 8 ASCII Base64Url characters, and scan section names must
match `mftlib-block-<volume>-` plus 32 ASCII hex digits for the channel's volume.

**Update (owner ruling 2026-11-10, issue 936):** elevated runs on a throwaway VHDX (Windows 11 build 26300) showed that
NTFS stores `MaximumSize` rounded down to a multiple of 512 KiB on a 4 KiB-cluster volume (214,643,302 requested became
214,433,792; 248,197,734 became 247,988,224, an undocumented granularity not hard-coded as a law), and that for 1 MiB and
2 MiB journals `FSCTL_CREATE_USN_JOURNAL` (and `fsutil usn createjournal`) returned success while keeping the old maximum
(64 MiB journals resized normally). Asked: "Fix it by classifying the outcome from the read-back (new outcome
`UsnJournalGrowthOutcome.Unchanged` when the size did not increase) and aligning the recommended maximum down to 1 MiB?"
The owner ruled: "Yes, both." Reporting a grow that did not happen is the same defect as silent clamping, and aligning the
recommended cap down to 1 MiB ensures a journal clamped to the cap does not sit just below an unaligned byte count on a
subsequent request.

**Update (small-volume ceiling, measured 2026-11-18):** the measurements are consistent with a volume-scaled NTFS ceiling explaining
the 1 MiB and 2 MiB observations above, but do not establish that cause for the earlier cases. Elevated runs with plain `fsutil` on
throwaway expandable VHDXs (Windows 11 build 26300) showed that on a 1 GiB volume, `deletejournal` then `createjournal m=64MiB` and a
later `createjournal m=256MiB` both read back a Maximum Size of 1,048,576 bytes, while on 4, 16 and 64 GiB volumes the same requests
read back exactly 67,108,864 and 268,435,456. On that host, a freshly formatted VHDX had no journal at first (`fsutil` error 1179)
and Windows created a default 1 MiB / 256 KiB journal shortly after. No Windows API reports this ceiling in advance, which is why the
soft cap stays and why MFTLib can only observe the ceiling after the fact, as `UsnJournalGrowthOutcome.Unchanged`. The exact ceiling
rule between 1 and 4 GiB is unmeasured.

**Update (owner ruling 2026-12-22, [issue 1636](/schoen/MFTLib/issues/1636)):** on a 3,725 GB volume (Windows 11 build 26300) a
request for about 5.1 GB was accepted and the journal read back 4 GiB.
Asked: "For MFTLib journal growth, should the library round each request up to a whole MiB before asking Windows and then report
'grew less than requested' for any remaining shortfall?" The owner ruled: "Yes, round up then report (Recommended)". Reporting a
grow that fell short as success is the same defect as silent clamping, and aligning the request removes the observed sub-MiB
rounding as a source of shortfall, so no tolerance figure is needed.

**Update (owner ruling 2026-12-29, [issue 1788](/schoen/MFTLib/issues/1788)):** "Let's include that link in the comments,
and bring back the hard-coded cap (4GB this time not 8GB)". The recommended cap is the smaller of 4 GiB and the 5% bound.
The 4 GiB figure is one named constant whose comment links
[Keeping an Eye on Your NTFS Drives, Part II](https://jacobfilipp.com/MSJ/journal2.html) (Microsoft Systems Journal,
October 1999: `MaximumSize` "is limited to 4GB"); Microsoft's current pages state no limit. Measured with
`fsutil usn createjournal` on Windows build 26300, on throwaway NTFS volumes of 64, 500 and 4000 GB, for new journals and
in-place grows: requests of 1024, 4095 and 4096 MiB were kept exactly, and 4097, 5120, 8192 and 43930 MiB all read back
4,294,967,296 bytes with exit code 0. Other builds and cluster sizes are untested. The override bypasses the recommended
cap and still rounds the size sent to Windows up to a whole MiB, and `UsnJournalGrowthResult.JournalSettings.MaximumSize`
reports what Windows kept. MFTLib remembers nothing between calls.

**Reason:** a recommendation above what Windows grants makes a consumer offer a size the volume never gets (5% of a 3.7 TB
volume is about 186 GB). The consumer could not see the cap before elevating, and silent clamping or reporting a grow when
Windows kept the old maximum would leave the tools misreporting the volume's journal state. UAC is not a security boundary
so an in-request guard protects little, and the owner's standing position is that the tool gives the user the information
and the levers and the user decides the size, which is why the override stays. Strict prefix-and-hex validation on pipe and
section names remains so the broker does not connect to or map caller-supplied kernel object names outside MFTLib's own
naming scheme.

**Revisit only if:** a Windows build keeps a journal above 4 GiB, Windows introduces a native volume query for a USN journal
size limit, or consumers need another growth outcome classification.

## One root per FileIndex, and FileIndexSet for multi-index queries

**Decision (owner rulings 2026-10-27, [issue 775](/schoen/MFTLib/issues/775) and [issue 829](/schoen/MFTLib/issues/829)):**
Each `FileIndex` coordinates one root: `FileIndexOptions.Root` (`RootKey?`) replaces `FileIndexOptions.Roots`,
`FileIndex.Status` (`RootStatus`) replaces `FileIndex.Roots`, and `FileIndex.StartWatchingAsync`,
`StopWatchingAsync`, `WaitForCatchUpAsync`, and `RescanAsync` take only a required `CancellationToken` and return
`Task<RootOperationResult>`. `FileIndex.RootEntry(CancellationToken = default)` returns the root `FileEntry` of that index
and throws `InvalidOperationException` (`"Root {root} has no block (state: {state})."`) when the index has no block.
`FileIndexOptions.DriveOpenProgress` and `IndexDriveOpened` are deleted. `DriveStatus` is renamed to `RootStatus`, and `SyntheticVolumeFacts.Apply` and `SyntheticVolumeFacts.Override` are the test package's volume seams.

`FileIndexSet` is a public sealed read-only query coordinator over a fixed ordered list of distinct-root `FileIndex`
instances (`new FileIndexSet(IReadOnlyList<FileIndex> indices)`, which rejects null entries and repeated `RootKey`s; nested roots such as `D:\` beside `D:\src` are accepted, see below). It exposes `Indices`, `Find`, `Search`, `Enumerate`,
and `EnumerateRows`; it has no `RootEntry` method (`RootEntry` stays on each `FileIndex`), no lifecycle methods, no events, and
does not implement `IAsyncDisposable` or `IDisposable`. `FileIndexSet` borrows one member's block at a time in `Indices`
order (or the single outermost available matching member for `Find`, or the single matching member for a `Subtree` anchor) and never
holds borrows across two members at once.

Nested members are answered by the outermost available member (owner ruling 2026-10-28, issue 844, replacing a
rejection): unscoped `Search`, `Enumerate` and `EnumerateRows` visit only the available members that sit under no
other available member, and `Find` picks the outermost available member whose root contains the path, with no fallback
to another member on a miss. Available means the member has a block it could lend (`Status.Block` is not null); an
Offline or failed outer member lets an inner one cover its own subtree. Containment is `RootPathMatcher.TryMatch`,
the matcher `Find` uses, recomputed per query pairwise over the members. A subtree-scoped query goes to the anchor's own
member, so no file is returned twice and each result's `Root`, `Parent` chain and anchor acceptance are the owning
member's. **Reason:** consumers register whatever roots they want; the set dedupes by reading only outermost available
members, and sharing the lookup matcher keeps queries and lookups in agreement. **Revisit only if:** a consumer needs
every containing member's rows.

Aliased roots are resolved at open (owner ruling 16, issue 844, 2026-10-28): a directory `RootKey` is lexical
(`GetFullPath`, trimmed separator, case fold), so two keys naming one folder through a junction, symbolic link, subst
drive, folder-mounted volume or 8.3 name would be neither duplicates nor nested, and the volume facts read from the
lexical path would name the wrong volume (a junction `C:\repos` to `D:\repos` is volume D). For a directory key the open
resolves the final path once, before reading the volume facts: Windows opens the directory following links
(`FILE_FLAG_BACKUP_SEMANTICS`, no `FILE_FLAG_OPEN_REPARSE_POINT`) and reads `GetFinalPathNameByHandleW` with the DOS
volume name, mapping the `\\?\` prefix to nothing and `\\?\UNC\` to `\\`; elsewhere libc `realpath`. The result is the
resolved root's host path: the volume facts, `RootDirectory`, the matchable prefix `Find` and set containment use, and
the set's duplicate check, which rejects two members whose resolved roots are equal, naming both keys and the path.
The consumer's `RootKey` stays the index's key. A missing directory settles Offline (an Offline root is never rescanned,
so it is never resolved; reopen it). A failed resolution falls back to the path as named with one diagnostic and never
throws. The result is read once per open: a re-targeted link needs a reopen. Cache adoption does not trust the key-derived file name: a walk block stores its walked root and warm start compares it with the resolved root (`WrongRootDirectory`, discard and rescan), and an MFT block is named for and stamped with its volume serial, so a link re-pointed to another folder or volume never adopts the old target's block. **Out of scope:** UNC shares that point
back at a local drive stay distinct roots, and no volume-serial plus file-ID identity is used. **Revisit only if:**
consumers need alias detection beyond the path (hard links, shares).

Added 2026-12-26 by the implementation of issue 1663, not part of the owner's ruling: when Windows normalization would
rewrite the mapped path, because a name ends in a space or a period, or the path contains `~`, the host path keeps its
`\\?\` or `\\?\UNC\` prefix. The volume facts and a walk read the host through that path. `RootDirectory`, the matchable prefix `Find` and set
containment use, and the set's duplicate check use the form entry paths render, which has no such prefix.

Callback reentrancy is one process-wide rule, not a per-index one: a lifecycle call (`StartWatchingAsync`, `StopWatchingAsync`,
`RescanAsync`, `DisposeAsync`, an unsettled `WaitForCatchUpAsync`) from inside a `Changed` or
`WatchChanged` handler of any `FileIndex` throws `InvalidOperationException`, whichever index the call names, because separated indices
whose handlers stop each other would otherwise deadlock both pumps ([contract](watch-lifetime.md)).

**Reason:** git-wizard registers one index per repository root and file-wizard needs each volume queryable as its open
settles. Each index has independent view ownership while MFTLib issue 844 rulings 5 and 15 share storage and watches
within a volume scan and deduplicate outermost-member queries. FileIndexSet supplies cross-index reads without taking
over member lifetimes. Reentrancy remains process-wide because callbacks can deadlock across independent scans as
well as among views of a shared scan.

**Revisit only if:** a consumer requires a cross-index atomic snapshot borrow across multiple roots at once.

## Names are interned by exact spelling

**Decision:** a block stores each distinct name once, keyed by its exact ordinal UTF-16 spelling. The hash folds case
(one `NameFolding` routine: invariant simple uppercase per UTF-16 unit, `Rune` casing for valid pairs), so every casing
of a name shares one chain and one tag, but identity is the ordinal comparison of the text. `FileEntry.Name` and
`IndexRow.Name` return the spelling the row was written with, a case-only rename interns the new spelling and swaps the
row's identifier, and rows that share an old spelling keep it. An ignore-case lookup collects every casing in the chain;
`Find` under ignore case prefers the child whose name matches ordinally, else the lowest row. Case-sensitive queries
compare the original pattern ordinally. Ignore-case matching is the ordinal match of the fold of both sides, whatever the
width of the stored name. `BlockValidationResult.InvalidNameDescriptor` now reports only the eager name-region geometry
failures in the header (counts past capacities, a bucket count off the formula, fewer pool bytes than entries); a corrupt
entry or identifier is found lazily by the read that touches it, which throws `InvalidDataException` and writes a
`Diagnostics` line.

**Reason:** the name-encoding consult converged on exact spelling: the first-spelling-wins rule of the spike would have
changed the name a consumer reads back after a case-only rename and would have made case-sensitive roots lose a
spelling. The cost is one entry per extra casing, estimated at 1 to 3 percent of distinct names.

**Revisit only if:** the real-drive count of ordinal-distinct names exceeds the ignore-case-distinct count by enough
to matter for block size.

## Row enumerator copies share one resource owner

**Decision:** every struct copy of an `IndexRowEnumerator` shares one resource owner holding the active name pass and one
reusable buffer for ASCII names. Advancing any copy invalidates older copies: their `Current` and `MoveNext` throw
`InvalidOperationException`. Disposing through any copy returns the borrow and the resources and makes every copy throw
`ObjectDisposedException`.

**Reason:** a row is valid only until the enumerator advances, so an older copy can never be valid again; a per-copy
buffer would cost an allocation per copy, and a shared buffer without invalidation would let a stale copy read another
copy's name.

**Revisit only if:** a consumer needs two independent cursors over one enumerator, which `GetEnumerator` already gives
with a separate borrow.

## One exact multi-name search returns per-name lists aligned with the request

**Decision:** `FileIndexSet.SearchExactNames(IReadOnlyList<string> names, SearchQuery? filter = null, CancellationToken cancellationToken = default)`
returns one list per requested name, tagged by position: result `i` belongs to `names[i]` and, absent concurrent
mutation, equals `Search` with the filter plus `NamePattern = names[i]` and `NameMatchMode.Exact`. The filter carries
every predicate except the name; a filter with a `NamePattern` throws `ArgumentException`, its `MatchMode` is ignored,
and `null` means no other predicate. Duplicate names are answered independently. The member exists on the set only;
`FileIndex.SearchExactNames` stays internal. It returns materialized lists, with no streaming form.

**Reason:** one borrow and one posting gather per member serve all of git-wizard discovery's names, instead of one full
pass per name. Positional tagging needs no comparer, matches the library's name fold exactly and allows duplicate
requests, where a comparer-keyed dictionary would not reproduce the fold. git-wizard calls `FileIndexSet.Search` only,
so a single-index form has no consumer production caller. The three single-pattern forms stay as recorded in F26.

**Revisit only if:** a consumer needs the multi-name search on a single `FileIndex`, or needs it streamed.

## A held-handle delete is two events: DeletePending then Deleted

**Decision (owner ruling 2026-11-02, issue 891):** when POSIX delete semantics move an open file into `\$Extend\$Deleted`, the `RenameNewName` record emits `FileChangeKind.DeletePending` with the row's pre-move path (`PreviousPath` is null), writes the full pre-move path into the row's name column (`RowFlags.DeletePending` means the name column holds the full pre-move path), sets `RowFlags.DeletePending` (persisted in the block), and hides the row from every query (`IsDeleted` is true, `LiveRowCount` drops, and `Search`, `Enumerate`, `EnumerateRows`, `Find`, `Children` and `Root` exclude it, including when `IncludeDeleted` is true). The move is never reported as `Renamed`, and subsequent modifications or close records from the handle holder on the pending row report nothing. When the last handle closes and the journal delivers `FileDelete` for the same record and sequence number, `JournalMutator` materializes `Path` verbatim from the name column and restores `Name` from its last segment without walking the parent chain, completes the tombstone (`RowFlags.Tombstone`, clearing `RowFlags.DeletePending`), and emits `FileChangeKind.Deleted` with the same pre-move path and name once; a second delete on the tombstoned row is dropped. Detection is an internal, injectable predicate over the rename target held by `JournalMutator` (defaulting to a parent row named `$Deleted` under `$Extend` under the volume root at record 5) and exposed to tests through `MFTLibTestExtensions`. Consumers remove the entry on `DeletePending` and treat the later `Deleted` for an entry they no longer hold as the expected completion.

**Reason:** the name is gone from the namespace at the move, so consumers must drop the entry then; the later delete is real and must not be swallowed; the detector is a seam because the trigger set may grow.

**Revisit only if:** NTFS or another supported rename-to-trash mechanism needs an additional default predicate arm behind the detector seam.

## A scan streams: three ordered phases, one counter, scratch blocks and no fault order

**Decision (owner ruling 2026-11-13, issue 939):** every MFT producer (local volume, dump and broker) writes rows
while the volume or dump is still being parsed, in the ideal-API shape rather than interleaved phases.
`IndexScanPhase` is `Walking`, `Scanning`, `Indexing`, `Finished`; `ParsingMft` and `Transferring` are deleted,
and a root never moves back to an earlier phase within a scan. `Scanning` carries one counter that never decreases:
`IndexScanProgress.WrittenRowCount` is the records processed, out of `ExpectedRowCount`, the native slot count.
`Indexing` (posting build plus flush) carries no count, and `Finished` is unchanged. Among several faults in one scan
there is no ordering promise; the exception types are unchanged. A block that already exists when the parse fails is
that failed scan's scratch space: a dump the parser rejects now costs a created-then-discarded block. The native ABI
is 12.

**Reason:** writing rows from the parse's own slices removes the serial transfer stage (a 2,000,000-slot dump went
from 668 ms to 221 ms in the prototype; a live 15.8 million-record volume from about 17.9 s to about 13 s, against a
read floor of about 12.5 s), and an interleaved pair of phases would make a consumer that assumes parsing finishes
before transfer starts see the phase flip back and forth. Neither consumer displays more than the phase and its count.

**Consumer migration:** file-wizard `ScanProgressPresenter.cs`, `IndexSession.cs`, `DriveScanProgressBoard.cs`,
`UpdateHandler.cs`; git-wizard `Program.WatchOutput.cs`, `LiveWatchViewModel.Readiness.cs`,
`IndexVolumeChangeSource.ScanProgress.cs`.

**Revisit only if:** a consumer needs a count during `Indexing`, or a fault order it can act on.

## MFTLib returns file bytes; the consumer hashes them

**Decision (owner ruling 2026-11-19, issue 979):** `FileIndex.ReadInlineContentAsync(IReadOnlyList<FileEntry>,
InlineContentHandler, CancellationToken)` returns the bytes of small files, the unnamed resident `$DATA` of each entry's
base record, and does nothing else with them. It computes no hash and keeps no digest, and no hashing option is added.

Only a base record that states its whole content is trusted: a record with an `$ATTRIBUTE_LIST`, a second unnamed
`$DATA`, or `FILE_ATTRIBUTE_REPARSE_POINT` set in `$STANDARD_INFORMATION` is `NotInline` even when its first unnamed
`$DATA` is resident, because the attribute list or the reparse data can change what the file's bytes are, and a resident
value that is only part of them would be hashed as the whole.

**Reason:** the owner's words were that hashing "is a bit too fw-specific", and that the API should be a generic "get file
bytes" call with file-wizard still doing the hashing. The consumer production caller is file-wizard
`FileWizard/ContentHashRun.cs`, added by file-wizard's pin-bump pull request; the sample caller is the Direct sample's
`content` verb.

**Revisit only if:** two consumers need the same digest and neither can compute it as cheaply from the lent span.

## Inline content is read on demand, not stored in the block

**Decision (owner ruling 2026-11-19, issue 979):** the cached block holds no file content and has no residency flag.
The consumer passes entries and the source re-reads their MFT records: the records are sorted by number, neighbours are
read together in bounded pieces, each record is fixed up and checked, and the value is copied out. The row layout is
unchanged: `MftCompactEntry` and the block's row columns gain no content field and no residency field. The block format
version is 12 with that unchanged layout, because every scan now checks the volume serial on its scan handle before
the first row and a version 11 block carries no such proof (owner ruling 2026-11-20, issue 979: every block written
before the check cold-scans once, and no "scan verified" header field is added). A normal open discards a version 11
block and cold-scans; a cache-only (`ExistingOnly`) open declines the root and leaves the block in place. A consumer submits its small candidates and
partitions by `InlineContentOutcome`.

**Reason:** a content region in the block would add about 1.37 GB of cache on the owner's machine, and a stored
residency flag goes stale on journal events that do not invalidate size (a size does not predict residency). Reading
on demand stays as fresh as the file system's own metadata: a spike overwrote 50 resident files per volume without a
flush and both read mechanisms returned the new content at once, and a file grown to 4,000 bytes read as nonresident at
once. Dump sources are read the same way from their own saved records and never touch the live volume, which is also
what lets the Linux tests and the unattended sample exercise the member. The coalescing gap of those reads (64 KiB) was
chosen by measurement: a 1 MiB gap makes a sparse request read most of the MFT.

**Revisit only if:** a consumer needs the content of most files on a volume often enough that rereading the MFT per
call costs more than a stored region, or a Windows record-level call is measured faster for sparse requests.

## Inline content is delivered by a callback that lends a span

**Decision (owner ruling 2026-11-19, issue 979):** answers reach the consumer through `InlineContentHandler`, called
once per input position with a `readonly ref struct InlineContentResult` (`Index`, `Outcome`, and `Content` as a
`ReadOnlySpan<byte>` valid only during the call). The handler runs serially, in unspecified order, on a thread-pool
thread, and an exception it throws propagates unchanged from the returned task, even when a cancellation was also
requested. The call returns one `RootOperationResult`: `Succeeded` after every position was answered, `NotApplicable`
when the root has no source that can read records (a directory walk, an index opened without a source), `Failed`
with the exception for a volume, broker or dump fault.
The library has no `IAsyncEnumerable`.

**Reason:** two outside opinions (Gemini `gemini-4-neon-high` and OpenAI `gpt-6-astra`, both at high effort, given one
neutral brief) each picked the callback over a materialized list and two async-stream shapes, as the closest fit to
`FileIndex`: Task-returning verbs that report one `RootOperationResult`, plus `IndexRow`-style borrowed data. A lent span
lets the consumer hash or parse in place with no per-file allocation.

**Revisit only if:** the library adopts `IAsyncEnumerable` elsewhere, or a consumer needs to pull answers at its own pace.

## A broker inline content chunk holds 1,677,720 record reads, and its refused prefix follows record order

**Decision (owner ruling 2026-12-04, issue 1114):** only the index plan of `ReadInlineContentAsync` knows the caller's
input positions. Every reader, and the broker wire, answers with the index of a request within the requests it was
handed; a broker request is 10 bytes (record number and sequence number), so one chunk holds up to 1,677,720 record
reads. The observable boundary moves with it: a call with a positive number of record reads within that limit opens one channel and has no
second open that could be refused, and a call beyond it can still fail at a later chunk's open after the earlier chunks'
answers. Those earlier answers are a prefix of the reads sorted by record number (equal records in input order), not
necessarily a prefix of the caller's entries; on such a refusal the handler has seen all earlier chunks' answers plus every
answer decided without I/O, and a refusal at the first open still delivers nothing. The failure rule itself is unchanged.

**Reason:** each layer says what it means. A reader reports the request index within the memory it was handed, and the
client checks each chunk's answers with one bitset sized by the chunk, not by how far apart the caller's positions are.
The owner approved the end-to-end change ("yeah let's do it. end-to-end") on the condition that it lands before 0.3; no
memory or speed gain is claimed or measured.

**Revisit only if:** a consumer needs answers to arrive in input order across a chunk refusal, which would need an
ordered-reply contract this ruling does not provide.

## Inline file content is returned regardless of file permissions

**Decision (owner ruling 2026-11-19, issue 979):** `ReadInlineContentAsync` returns the bytes of small files whatever
their access control lists say, and it is the only place MFTLib hands out file content read from raw MFT records.
`FileEntry.Open` and `OpenStream` are distinct: they open through the operating system, which applies the file's ordinary
permissions. The raw read of an MFT record does not consult access control lists, so a file the caller's account cannot open is returned too when its data is resident.

**What changes:** before this member the library handed no caller file bytes past file permissions. Content passed through the elevated
process's scan buffers and was discarded, and the cache block and the shared block section hold rows and names only.
With it, a caller that is already elevated and reads a raw volume directly, or that reads a dump, receives the bytes
of small files regardless of file permissions. A broker-sourced index reads in the elevated broker and returns those
bytes to its unelevated caller.
The sentence "file contents are never read" in the
[no-privacy-promise ruling](#no-privacy-promise-full-mft-metadata-retention-is-the-default) is replaced accordingly.

**Reason:** metadata scans already bypass per-file access checks for the same reason, and the owner chose to carry that
property to content so a consumer can hash every small file, including ones its user cannot open. A same-user process
cannot attach to a live broker session by the pipes' construction. The broker never listens: the unelevated library
creates the control pipe and every volume-channel pipe as the server, and the elevated broker is the only client
(`MFTLib/Broker/Client/BrokerProcess.Launch.cs` creates the control pipe, `MFTLib/Broker/Client/BrokerProcess.Channels.cs`
and `MFTLib/Broker/Client/BrokerPipes.cs` each channel pipe, and `MFTLib/Broker/Launch/DefaultElevatedEntryRunner.cs`
connects to them). Each server pipe is created
by `BrokerPipeAccess.CreateServer` (`MFTLib/Broker/Client/BrokerPipeAccess.cs`) with one instance and a security
descriptor whose only rule allows the library process's own user SID, and `PipeOptions.CurrentUserOnly` on other
platforms; the broker checks that descriptor after it connects (`VerifyServerRestrictedToCurrentUser`). Each pipe name
is `mft-` plus 8 Base64Url characters from 6 random bytes, which the broker's command line shows to any same-user process. What a
session does not do is authenticate which same-user process connects: the library accepts the first client of the single
instance and does not compare the client's process or integrity level, so a same-user process that connects before
the real broker would play the broker and the real broker would fail to connect. That process receives the requests (volume
letters and, for content, record numbers with sequence numbers) and can answer with invented rows or bytes, but it
reads no file and sees no content, because content flows from the broker to the library and the library end is held by
the library process itself, which a same-user process can only reach by already reading or duplicating handles from that
process. This was established by reading those files, not by an attack attempt.

**Revisit only if:** a consumer needs the content read to honour file permissions (it would have to open the file), or a
session authenticates its broker and the content read should then be limited to that identity.

## A failed group read is salvaged in bounded rereads with a cursor

**Decision (owner ruling 2026-12-04, issue 993):** a native inline content call rereads at most 256 records
(`kMaximumRereadsPerCall`) after a short or failed group read, then returns. The call reports a salvage cursor (the end of
the failed group's requests) and the caller hands it back, so the next call skips the group read and rereads the
following records on their own ([broker lifetime](broker-lifetime.md)). A record's answer never depends on which records
share its read, and the channel watchdog still fails a read that makes no progress for 30 seconds.

**Reason:** the rereads of one failed 8 MiB group can number 8,192 at 1 KiB records, about 33 seconds at 4 ms each on
failing media, past the 30-second limit, so a read that was still recovering could be reported failed. Marking every
undelivered record `Unreadable` instead would make a record's answer depend on which records share its read.

**Revisit only if:** the reread limit proves too small or too large against measured failing media.

## The InlineContent family names the content read

**Decision (owner ruling 2026-11-19, issue 979):** the public names are `FileIndex.ReadInlineContentAsync`,
`InlineContentHandler`, `InlineContentResult` and `InlineContentOutcome` (`Returned`, `NotInline`, `Superseded`,
`Unreadable`), all in `MFTLib.Index`. Doc comments call the bytes "resident `$DATA`".

**Reason:** "resident" already names page residency on `FileIndex` (`ReleaseResidentPages`), so a `Resident` family would
mean two things on one type. "Inline" says the bytes sit inside the MFT record, and the outcome names say what a
consumer does next: take the bytes, open the file, drop the entry, or report a damaged record.

**Revisit only if:** NTFS terminology or a second kind of inline data (for example in an attribute list) makes the name
ambiguous.

## The MFT record reader serves inline content

**Decision:** `NativeMftRecordReader.ReadContent` reads resident data by record and sequence number.

**Reason:** the watch uses the journal's names. Scan reconciliation requires the complete link set
and USN from one NTFS layout query, which raw record reads cannot supply.

## The block carries a live file count beside the live row count

**Decision (owner ruling 2026-12-02, file-wizard issue 926):** `RootBlockStatus.LiveFileCount` reports live files,
counting each MFT file once across all of its names, read from the block header (`live file count`, offset 76) in one
8-byte-aligned atomic word with `LiveRowCount` (offset 72). `BlockWriter` publishes the pair together on every row
transition, for both producers, the journal mutator and block growth; it is never computed by a pass over the rows, at
scan end or on open. A block of an earlier format version is discarded and the root cold-scans. `RootRow` sits at
offset 128 and the root key text at offset 164, so the longest directory root key is 1,965 UTF-16 code units.

**Reason:** file-wizard prints "Index current, N files". Its CLI computed N with a synchronous pass over every row of
every drive after each scan (about 28.6 million live rows on the owner's machine), and its UI could not afford that pass,
so it showed the directory-including `LiveRowCount` instead and the two front ends disagreed. A header count gives both
the same quantity for free, and a pass of that size defeats MFTLib's purpose as the fastest way to enumerate a volume.

**Revisit only if:** a consumer needs a count by another row property (for example by attribute or by subtree), which a
header field cannot answer.

## Query test counters and checkpoint observers compile out behind one build property

**Decision (owner ruling 2026-12-04, [issue 1077](/schoen/MFTLib/issues/1077)):** `BlockFile.NameRegionAccessCount`, `BlockFile.ChainLinkVisitCount`, `SubtreeMembership.ParentReads`, and the per-call `Action? checkpointObserver` parameters on `NamePool.TryFindOrdinal`, `NamePool.WalkChain`, `NamePool.ChainWalker`, `NameQueryMatches`, `PostingCandidates` and `CandidateCheckpoint` stay as test instrumentation and are compiled out of the shipping library behind `-p:QueryTestInstrumentation=true` (`QUERY_TEST_INSTRUMENTATION` defined only on `MFTLib` and `MFTLib.Tests`). Wiring uses the single MSBuild property on the existing six managed projects (redirecting their outputs under `artifacts/query-tests/<Project>/` or `<MFTLibSmokeArtifactsDirectory>/query-tests/<Project>/`), with no new projects, solution configurations, lock files or friend assemblies, and shares the one native build read-only across both managed flavours. The bar for the shipped `MFTLib.dll` is complete metadata erasure: no counter field, property, getter or helper `MethodDef` (`partial void CountNameRegionAccess();` erases in shipping), no `System.Action` observer field on the four query types, and no observer parameter on any of the seven shipping signatures, enforced at pack/publish time, in the test suite, and during release package validation.

**Reason:** MFTLib exists to enumerate and query NTFS volumes as fast as hardware permits, so micro-optimizations on hot query paths count. Unsynchronized shared `long++` increments on region and subtree reads and delegate slots threaded through every name and posting walk add runtime cost with no production reader, while the 18 counter and checkpoint-observer tests prove non-read, amortized-chain and exact-checkpoint invariants cheaply when compiled into an isolated test flavour. Adding three dedicated `.csproj` files would add project-maintenance overhead that one property on `Directory.Build.props` avoids, and the native library needs no second compile.

**Revisit only if:** a production consumer requires runtime query telemetry on `FileIndex`, or the query representation changes enough that structural assertions replace the counter and checkpoint proofs without loss of coverage.

## The whole-result parse entry points stay

**Decision (owner ruling 2026-12-05, issue 1130):** the whole-result parse path stays: `MftDumpInput.Parse`,
`MftVolume.ReadRecordBatches`, `MftResult`, `MftVolume.ParseToResult`, and the two whole-result native exports
(`ParseMftRecordsWithProgress`, `ParseMftDumpInput`) with their tests and the Benchmark callers. None of it becomes public.

**Decision (owner ruling 2026-12-19, issue 1587):** `MftDumpInput.ReadRecordBatches` and its four tests also stay as the
dump-file twin of `MftVolume.ReadRecordBatches`.

**Reason:** it is the one-call way to get parse results, a useful gut check on the parser. Without it, a caller or a
test that wants the records of a small dump would have to assemble them from the streaming slices. The parser tests and
two Benchmark callers (`native-timings` and its memory measurement, `MeasureNativeMemoryAsync`, which later moved to the
streaming parse `OpenSliceStream` while these whole-result entry points remain for tests and `NativeParseDemo`) used it.
`NativeParseDemo` (a C++ program in the repository, not shipped) is the reasoned native caller of `ParseMftDumpInput`: it
exercises the one-call parse from outside .NET, and `NativeParseDemoTests` compares its output with the managed whole-result
parse (owner consent 2026-12-05, issue 1130).

**Revisit only if:** a second path that returns records in one call replaces it, or the parser tests and the Benchmark
verbs stop needing parse results as a whole.

## Native export names use the `Mft` casing

**Decision (decide-and-report, 2026-12-05):** the native exports that spelled the NTFS name `MFT` use `Mft`, as the
repo's identifier rule says and as `ParseMftDumpInput` already did: `ParseMFTRecordsWithProgress` is
`ParseMftRecordsWithProgress`, `ParseMFTRecordsStreaming` is `ParseMftRecordsStreaming`,
`GenerateSyntheticMFTSizedUtf8` is `GenerateSyntheticMftSizedUtf8` and `GenerateFixtureMFTUtf8` is
`GenerateFixtureMftUtf8`. The `WithProgress` and `Streaming` words stay: with the whole-result and streaming paths both
kept they carry meaning. `MFT_NATIVE_ABI_VERSION` and `MFTLibNative.ExpectedMftNativeAbiVersion` move from 16 to 17,
because the export table changed.

**Reason:** one spelling of the NTFS name across the export table, the managed imports and the scripts that pin the
export list. Nothing has shipped, so the rename costs only the listed edits.

**Revisit only if:** the owner prefers another casing for the NTFS name in exports.

## The scan diagnostic counts are unsigned

**Decision (decide-and-report, 2026-12-05, [issue 1130](/schoen/MFTLib/issues/1130)):** `RootBlockStatus.AccessDeniedSubtreeCount` and `RootBlockStatus.SkippedRecordCount` are `uint`, like `LiveRowCount`, `LiveFileCount` and `IndexScanProgress.WrittenRowCount`. Status reads the access-denied count directly from the block header, including on a warm open. The MFT producer saturates its `long` tally of skipped records at `uint.MaxValue`. That diagnostic is not stored, so a warm open reports zero skipped records.

**Reason:** `int` and `uint` are both 32 bits, but `int` cannot represent counts above `int.MaxValue`. Unsigned status properties preserve the full range of the header count and give the scan diagnostic the same range without changing the block format.

**Revisit only if:** a count must report a negative value or exceed 32 bits.

## The test harness clock is required

**Decision (owner, 2026-12-07, [issue 1256](/schoen/MFTLib/issues/1256), refs [issue 1248](/schoen/MFTLib/issues/1248)):** `BrokerTestHarness.StartInProcess` takes the client's `TimeProvider` as a required argument, and the internal `BrokerTestHarnessOptions.TimeProvider` and `RecordingBlockSectionWriter` clock are required. No overload or default keeps the real clock, and MFTLibTestExtensions gains no dependency on `Microsoft.Extensions.TimeProvider.Testing`: the consumer's test project supplies the fake clock.

**Reason:** a defaulted real clock let a test run on wall-clock time unnoticed, which the test rules forbid. A required argument makes the compiler list every caller, and a consumer that really wants real time says `TimeProvider.System` in the call.

**Revisit only if:** the package must serve a caller that cannot name a clock, which no consumer does.

## A test selects the memory block store through MemoryCacheDirectory

**Decision (owner, 2026-12-07, [issue 1254](/schoen/MFTLib/issues/1254)):** a consumer test keeps its cache blocks in memory through the public `MFTLibTestExtensions.MemoryCacheDirectory`. Its `Apply(FileIndexOptions)` sets the internal `FileIndexOptions.BlockStore` and a unique `CacheDirectory` name that is never created on disk, matching the `SyntheticVolumeFacts.Apply` precedent. `SyntheticBlock.WriteCached`, `SyntheticBlock.Edit` and `SyntheticCacheSlot.Acquire` gain overloads that take it beside their directory-string forms, which stay for tests whose point is the real file, and it carries its own `InspectCached` and `DeleteCached`. `SyntheticVolumeFacts.ApplyPresence` and `SyntheticVolumeFactsResult.IsRootPresent` state whether a root is present, so a synthetic volume needs no host directory. Production `CacheMode.Disabled` keeps its delete-on-close temporary file.

**Reason:** tests that write real block files pay for file creation, mapping, flushes and Defender scans on every open ([issue 1253](/schoen/MFTLib/issues/1253)). An option the test package sets keeps every store decision out of production code. The rejected alternative, a virtual directory string every public cache API resolves to the memory store, would have made production code consult a test registry.

**Trade-off accepted:** consumer production code that calls the public `CacheDirectory.DeleteCached(path)` or `InspectCached(path)` reads the file system, so its tests keep a real cache directory.

**Revisit only if:** a consumer's production cache commands must run against the memory store in its tests.

## A synchronous test handler waits for recorded watch state through FileIndexTestAccess

**Decision (owner, 2026-12-09, [issue 1366](/schoen/MFTLib/issues/1366)):** `MFTLibTestExtensions.FileIndexTestAccess.WaitForWatchCondition(FileIndex, Func<bool>, CancellationToken)` blocks the calling thread until a persistent consumer condition holds. It evaluates the condition on the calling thread at once, then re-evaluates on coalescing wake-ups from the index's watch pump: before and after `Changed` delivery for an applied batch, before and after `WatchChanged` delivery for the caught-up marker, and for pump-ending faults once the fault and any recovery it queued are readable through `Status` and again once `WatchChanged` is delivered. Multiple signals before the caller runs coalesce into one re-evaluation, so callers wait on persistent state rather than transient edges; faults that leave the watch running (such as capacity exhaustion after a batch's `Changed` delivery) are outside this signal. A condition that already holds returns at once; cancellation ends the wait with `OperationCanceledException`. It forwards to one internal per-scan hook, `IndexHooks.WatchPumpStep`, which is null in production.

**Reason:** git-wizard's last four `SpinWait.SpinUntil` polls ([git-wizard issue 841](/schoen/git-wizard/issues/841)) run inside its own synchronous test hooks while that hook holds a lock the library's next delivery needs, so no public event can reach them: they wait for state the pump records before it delivers. The member is synchronous and evaluates the condition on the calling thread because every caller is such a hook, and a condition evaluated on another thread could block on a lock the hook holds. The consumer supplies the condition, so the package does not grow a predicate per kind of state; the existing `BeforeWatchChanged` and `PumpFaultSettlementWrapper` hooks do not serve, because the first fires only for batches and the second runs before a fault's recovery makes the root read `Recovering`.

**Revisit only if:** a consumer needs to wait for state that a rescan or recovery records outside the pump; that needs its own step, not a wider meaning for this one.

## Broker pipe names use `mft-` plus 8 Base64Url characters

**Decision (owner ruling 2026-12-10, [issue 1315](/schoen/MFTLib/issues/1315)):** production broker control and channel pipe names are `mft-` followed by 8 ASCII Base64Url characters encoded from 6 cryptographically random bytes (12 UTF-16 units total), replacing `mftlib-broker-` plus 32 hex digits (46 UTF-16 units).

**Reason:** on Linux, .NET maps a bare pipe name to `<TMPDIR>/CoreFxPipe_<name>` against the 107-byte `sun_path` limit. The 46-byte name left only 49 bytes for `TMPDIR`, causing live-pipe fixtures under nested isolated temp roots (50-80 bytes) to end `Inconclusive`. Shortening the name to 12 bytes raises the `TMPDIR` budget to 83 UTF-8 bytes so live-pipe fixtures run their real connect and broker assertions; roots above 83 bytes still fail clearly in setup with the measured arithmetic instead of returning `Inconclusive`.

**Revisit only if:** isolated Linux test roots exceed 83 UTF-8 bytes or broker pipe names need a different format.

## One internal shared row-scan core and cadence counter; public query shape waits for the pilot

**Decision (owner ruling 2026-12-05, [issue 1130](/schoen/MFTLib/issues/1130), [issue 1435](/schoen/MFTLib/issues/1435)):** the nine internal row-scan loops behind `Search`, `SearchExactNames`, `Enumerate`, `EnumerateRows` and `Children` share one internal scan core (`RowScanCore`, `RootRowScan`) and one cancellation cadence counter (`ScanCheckpoint`), deleting `RowScanner`, `CandidateCheckpoint`, `SearchEngine.RootScan` and `RowEnumerationSegments` outright with no compatibility adapters. `EnumerateRows` stays serial, and the table (`< 32768`) and candidate (`<= 65536`) parallel-partitioning thresholds stay unchanged as the control scheduler. Every public change (adding `VisitRows<TVisitor>` / `IRowVisitor`, deleting `Enumerate`, and changing partition/chunk sizes to 65,536) is deferred to a file-wizard pilot with paired measurements and a separate owner decision.

**Reason:** the query path carried nine copies of row acceptance and four copies of the 4,096-unit cancellation counter, so every change to acceptance, borrow handling or cancellation had to be repeated across nine loops. Struct-constrained filter and sink type arguments let Tier 1 RyuJIT specialize each loop without interface dispatch, boxing or per-row delegates, unifying the internals without changing the public API before consumer measurements settle the public shape.

**Revisit only if:** the file-wizard pilot produces paired measurements that justify a public `VisitRows<TVisitor>` API, deleting `Enumerate`, or changing the parallel partition/chunk size.

## `FileEntry.Open` and `OpenStream` take `FileOptions`, with a public `FileEntry.NoBuffering` constant

**Decision (owner ruling 2026-12-12, [issue 1452](/schoen/MFTLib/issues/1452)):** `FileEntry.Open` and `OpenStream` take a `FileOptions options` argument, `FileOptions.None` when omitted. `FileEntry.NoBuffering` is a public `const FileOptions` equal to `FILE_FLAG_NO_BUFFERING` (`0x20000000`), the one definition of that flag in the library. With it a returned stream has buffer size 0 and the caller owns sector alignment of buffer address, length and file offset; with `FileOptions.Asynchronous` the by-id handle is opened overlapped and the stream is asynchronous. The options apply to the by-id route and to the path route of a walk entry alike.

**Reason:** one member carries `Asynchronous`, `SequentialScan` and the unbuffered flag together, where a dedicated unbuffered overload would need a sibling for each combination, and no consumer writes a magic `(FileOptions)0x20000000` cast. `FileOptions` has no public member for `FILE_FLAG_NO_BUFFERING`, so the constant lives on the type that accepts it.

**Revisit only if:** a consumer needs open flags that `FileOptions` cannot express.

## `FileEntry.Open` and `OpenStream` take `bool preserveLastAccess`

**Decision (owner ruling 2026-12-15, [issue 1470](/schoen/MFTLib/issues/1470)):** `FileEntry.Open` and `OpenStream` take a `bool preserveLastAccess` argument, false when omitted. With the flag true on Windows the handle is opened with `FILE_WRITE_ATTRIBUTES` added and `SetFileTime` is called with a last-access value of -1 before the handle is returned, by id and by path, so reads through it do not move the file's NTFS last-access time while Windows last-access updates are on. A file that refuses the extra right (some system files owned by TrustedInstaller do: 75,061 of about 8.77 million opens on drive C in the timing run), or a refused marker call, is opened plainly instead; by id the plain open is made first and the marked handle replaces it, so a file that cannot be read costs one refused open; nothing is skipped and no refusal is reported, so that file's last access can still move. Off Windows the argument has no effect. With `FileAccess.Write` or `ReadWrite` the marker covers last access only: writing still changes the last-write time. There is no public policy or outcome type and no `out` parameter.

**Owner ruling, quoted from the issue, 2026-12-15 (file-wizard issue 1335):** "marking everything on the disk as "last accesed nowish" sounds like something I'd rather not have as a side-effect of this tool".

**Reason:** a consumer cannot set the marker itself, because MFTLib opens the handle. In [file-wizard issue 1335](/schoen/file-wizard/issues/1335)'s timing run a content search over old timestamps took 1,413 s on drive C and 252 s on drive F, and with the marker 778 s and 176 s. A `bool` is the whole choice a caller makes; the refusal fallback is the library's, so no consumer needs to count or react to it.

**Revisit only if:** a consumer needs to know which files refused the marker.

## `FileEntry.Open` returns a handle and `FileEntry.OpenStream` a stream

**Decision (owner ruling 2026-12-27, [issue 1741](/schoen/MFTLib/issues/1741)):** "yes, Open returns the handle and OpenStream is the stream."

`FileEntry` has one `SafeFileHandle Open(FileAccess access, FileOptions options = FileOptions.None, bool preserveLastAccess = false)`, for file and directory entries, and one `FileStream OpenStream` with the same parameters, for files. Both go through one internal opener, and `OpenStream` wraps the handle it returns.

A directory has no native .NET path open, so the library opens it with backup semantics on Windows and `open(2)` on Linux and macOS. Linux and macOS have no writable directory handle: write access or `FileOptions.DeleteOnClose` on a directory throws `ArgumentException` there. On Windows a junction or directory link opens as itself on both routes, since a by-id open cannot follow one; on Linux and macOS the open follows the link.

**Reason:** a handle answers metadata queries (timestamps, attributes, identity, security, reparse data) on a directory, where a stream means nothing.

**Revisit only if:** a consumer needs an open that these three arguments cannot express.

## A symbolic link to a file opens as the link itself

**Decision (owner ruling 2026-12-27, [issue 1746](/schoen/MFTLib/issues/1746)):** "yes open the link itself"

**No option to follow a link (owner ruling 2026-12-27):** "yeah leave it without the follow option. I agree we shouldn't encourage it, or leave it to the consumer to use the OS method"

`Open` and `OpenStream` on a file symbolic link do not follow it, by id or by path. On Windows the handle is on the link and a stream over it has length 0, the entry's size. Linux and macOS have no readable handle on a link (`O_NOFOLLOW` fails with `ELOOP`, and an `O_PATH` descriptor cannot be read), so there both throw `IOException`. Other reparse points open as before.

**Reason (not the owner's words):** the handle matches the row it came from, and a consumer reading files can never take a link for a second copy of its target. A consumer that wants the target follows the link itself.

**Revisit only if:** a consumer needs the target opened through the link's entry.

## `FileChange.Path` and `PreviousPath` are null when the ancestry cannot be rooted, and `FileChange.Name` is the display name

**Decision (public API review, 2026-12-16):** `FileChange.Path` is `string?` and `PreviousPath` stays `string?`; each is a full path or null, never a bare name or a relative path. They are null when the row's parent chain does not reach the root: a detached row, a broken or cyclic parent link, or a chain deeper than `BlockLayout.MaximumPathDepth`. `FileChange.Name` is the changed file's own name captured at the same moment and is never null. A `Renamed` change always has a previous location, so `PreviousPath` null on `Renamed` means the old ancestry could not be rooted; every other kind has no previous path, as before. A pending delete whose ancestry cannot be rooted stores only its name in the row's name column, so the later `Deleted` also reports no path. Damaged ancestry still never fails a batch or the watch.

**Reason:** the journal mutator put a bare name or a detached relative path in the same string as a full path, so a consumer could not tell a location from a name: git-wizard's `IsOutermostChange` parsed it as a rooted path and file-wizard applied path-based ignore rules to it. A nullable string forces the consumer to decide, and `Kind` already says whether a previous location exists, so no flag or second property is added beside a string that can be wrong. `Name` replaces file-wizard's read of the live `Entry.Name`, which is unreadable once the slot is reused.

**Revisit only if:** a consumer needs the previous name of a rename whose old ancestry cannot be rooted.

## Inline content capability means that the current block has a reader

**Decision (2026-12-16):** `FileIndex.CanReadInlineContent` is a side-effect-free Boolean that uses the same reader test as `ReadInlineContentAsync`. It follows the current block across rescans, is false for an enumeration or blockless root and for an MFT block opened from cache without a source, and throws `ObjectDisposedException` after disposal. It says nothing about application authorization, elevation or whether a read will succeed; `ReadInlineContentAsync` retains its `NotApplicable` and runtime failure behavior.

**Reason:** file-wizard must avoid copying candidate lists when every inline read would be refused. `Status.Producer == ProducerKind.Mft` cannot distinguish a warm MFT block with no reader. The consumer production caller is `FileWizard/HostInlineContentSource.cs`; the Direct sample's `content` verb also checks the property.

**Revisit only if:** consumers need an elevation or source-health capability, which is a separate promise.

## Scan progress `Succeeded` means that the producer finished

**Decision (owner ruling 2026-12-17):** the terminal `IndexScanPhase.Finished` sample's `IndexScanProgress.Outcome` of `Succeeded` means the scan producer finished and returned a block. It is reported before the block is committed and published, so a cancellation or failure during publication can follow a `Succeeded` sample and leaves the previous data in place. There is no later "published" progress signal; a caller that needs the published state reads the operation's `RootOperationResult` and the index's `Status`.

**Reason:** the sample is producer progress, and the published state already has its own source of truth.

**Revisit only if:** a consumer needs a progress signal that follows publication.

## Concurrent watch starts on one view count pending waiters

**Decision (owner ruling 2026-12-17, [issue 1543](/schoen/MFTLib/issues/1543)):** concurrent `StartWatchingAsync` calls on the same `FileIndex` join that view's `WatchRequest` and count their pending starts under `StateLock`, matching `RescanAsync` coalescing. Cancelling one caller ends only that call with its own `OperationCanceledException`; the view's watch request is withdrawn only when the cancelled start is the last pending start on that request and no start on that request already settled without cancelling. Stop-wins, gate ordering (no gate acquisition under `StateLock`) and request-identity checks stay unchanged: `StopWatchingAsync` still withdraws the view's request immediately and ends all waiting starts on it with `OperationCanceledException`, and a cancelled older start still ignores a newer replacement request on the same view.

**Update (owner ruling 2026-12-26, [issue 1665](/schoen/MFTLib/issues/1665)):** "Any settled start keeps it". Once any start on a watch request settled without cancelling, a failed or refused one included, no later cancelled start withdraws the request, whichever attempt it joined; only a stop or the view's disposal does. A request whose starts were all cancelled is still withdrawn with the last of them.

Existing documented contract, not part of the ruling's words: a rescan that publishes a block that cannot be watched also withdraws the request ([watch lifetime](watch-lifetime.md)).

**Reason:** dropping the shared `WatchRequest` when one of two concurrent callers cancelled surprised the non-cancelled caller with a cancelled result (`OperationCanceledException("The watch request was withdrawn while it was starting.")`) and dropped a watch it had requested. Counting pending starts aligns `StartWatchingAsync` with `RescanAsync`, where cancelling one coalesced caller ends only that caller's wait while the last departing waiter cancels and drains the shared work.

**Revisit only if:** a consumer needs a single caller's cancellation of a concurrent `StartWatchingAsync` to abort every sibling start on that view (which `StopWatchingAsync` already provides).

## The synthetic journal helper uses the index's one root

**Decision (owner ruling 2026-12-19, [issue 1586](/schoen/MFTLib/issues/1586)):** `MFTLibTestExtensions.FileIndexTestAccess.ApplyJournalEntriesAsync` takes the index, entries and cursor, with no `VolumeKey` argument. It forwards to the rootless internal `FileIndex.ApplyJournalEntriesAsync`; the volume-taking internal overload and its refusal tests stay.

**Reason:** each `FileIndex` coordinates one root, so the removed argument carried no information and only allowed a caller to name the wrong volume.

**Revisit only if:** the test package supports applying one synthetic batch to an index with more than one root.

## `SyntheticCacheSlot` names a lock file through one member

**Decision (owner ruling 2026-12-20, [issue 1614](/schoen/MFTLib/issues/1614)):** `MFTLibTestExtensions.SyntheticCacheSlot` exposes the static `LockPathFor(string blockPath)` and no instance `LockPath` property. A test names the held slot's lock file with `SyntheticCacheSlot.LockPathFor(slot.BlockPath)`.

**Reason:** two members did one job; `LockPathFor` expresses every call, including blocks that no slot holds.

**Revisit only if:** the test package gains a use for the held slot's lock file that `LockPathFor` over `BlockPath` cannot express.

## `FileEntry.Open` and `OpenStream` throw the same exception types for MFT and walked entries

**Decision (owner ruling 2026-12-26, [issue 1688](/schoen/MFTLib/issues/1688)):** `FileEntry.Open` and `OpenStream` throw the same .NET exception types for MFT and walked entries: `UnauthorizedAccessException` for access denied, `FileNotFoundException` for a file that no longer exists, and `IOException` carrying the HRESULT for every other operating system failure, including a volume that cannot be confirmed.

**Reason:** a consumer's catch blocks must not depend on which producer made the row.

**Applied to two further differences (agent's reading of the ruling, not the owner's words, [issue 1685](/schoen/MFTLib/issues/1685)):** a walked entry whose parent directory no longer exists throws `FileNotFoundException`, with .NET's `DirectoryNotFoundException` as the inner exception, as the file is gone either way. They refuse an `options` bit that is neither a `FileOptions` value nor `FileEntry.NoBuffering` with `ArgumentOutOfRangeException` before either route opens anything.

**Revisit only if:** a consumer needs to tell the two producers apart by exception type.

## `FileEntry.OpenStream` refuses a directory entry with `EntryIsDirectoryException`

**Decision (owner ruling 2026-12-27, [issue 1685](/schoen/MFTLib/issues/1685)):** "it should throw EntryIsDirectoryException, derived from IOException"

`OpenStream` on a directory entry throws `MFTLib.Index.EntryIsDirectoryException` on both routes, with nothing opened. A walked entry recorded as a file whose path is now a directory throws the same type. `Open` returns a handle on the directory.

**Reason:** a stream of a directory's bytes means nothing. Neither "access denied" nor "not found" describes the refusal, so it has its own type, and it derives from `IOException` so a handler for that type skips the entry.

**Revisit only if:** a consumer needs a stream over something a directory holds.

## An unusable cache directory has its own failure kind

**Decision (owner ruling 2026-12-27, [issue 1702](/schoen/MFTLib/issues/1702)):** "new failure kind". An unusable
cache directory never throws from `FileIndex.OpenAsync`: a `Persistent` open scans into a private block, and a
cache-only open fails the root with `RootFailureKind.CacheDirectoryUnusable`.

**Reason:** `InUse` would tell users to wait for another owner to close, and a broken directory never clears by
waiting.

**Revisit only if:** the consumers come to handle an unusable directory and lock contention the same way.

## `JournalCatchUpLostException` carries no recovery classification

**Decision (owner ruling 2026-12-27, [issue 1701](/schoen/MFTLib/issues/1701)):** "yes delete it"

The exception carries its message only. `WatchFault.IsRecovering` says whether another scan follows a `CatchUpLost` fault, and `RootWatchStatus.IsRecoveryStopped` says whether the volume's automatic recovery has stopped. `MFTLibTestExtensions.SyntheticNotifications.CreateWatchFault` takes the retry decision for a fabricated lost catch-up.

**Reason:** the same fact was public three ways, and `FileIndex.RescanAsync` returns the exception only when recovery stopped.

**Revisit only if:** a consumer holds the exception without its fault or the volume's status and needs the classification.

## One watch event carries state changes and faults, ordered by `Version`

**Decision (owner rulings 2026-12-27, API walk stop 3, [issue 1728](/schoen/MFTLib/issues/1728)):** "WatchChanged with
Version makes sense." and, to the build list below, "yes, build that".

`FileIndex.WatchChanged` (`Action<WatchChange>`) is the only watch event. `WatchChange` carries `Root`, `Watch` and
`Fault`. Every event takes the root's next `RootWatchStatus.Version`, a `Subscriber` or `CapacityExhausted` fault that
leaves `State` as it was included, and a fault that changes the state is one event carrying both. Every attached view
receives every event, except that a `Subscriber` fault reaches only the view whose `Changed` handler threw.

Added by the implementation, not part of the owner's words:
- A `Subscriber` fault takes a version of the root's one counter, so the other views see a gap where it was. Each view
  still receives each of its events exactly once in strictly increasing version order, and "apply only a larger version"
  tolerates the gap.
- A `Volume` or `Apply` fault moves the root straight to `Recovering`. The live-journal check runs before the fault is
  settled, so a stop during the check wins and drops the fault, and a start during it runs its own attempt.
- A failed recovery restart raises its `Recovery` fault from the restart, with the lifecycle gate held.
- A lost catch-up that changes no state while no view requests the watch concerns no watch and is no event.
- A stop, a cancelled start's withdrawal and one view's disposal deliver on the thread pool, so a stop returns its task
  while a fault handler is still held.
- A journal check that throws no longer prevents the recovery that the fault announces.

The rest of the watching surface (API walk stop 4) was read through and stands as it is. Owner, 2026-12-27, same issue:
"yeah that all lgtm".

**Reason (written by the implementation, not the owner's words):** with a state event and a fault event, the same fault object was delivered twice for six of the eight fault
kinds, and a consumer had to recognize the pair. The version orders an event against a read of `Status`, which a
boolean "state changed" flag could not: a consumer that seeds from `Status` drops an event that is older than its read.

**Revisit only if:** a consumer cannot order or tell apart its events by `Version` and `Fault`.

## Lifecycle calls and scan progress keep separate outcome enums

**Decision (owner ruling 2026-12-27, API walk stop 3, [issue 1728](/schoen/MFTLib/issues/1728)):** "yeah I think having
two enums is fine if they serve distinct purposes"

`RootOperationOutcome` (`Succeeded`, `Failed`, `NotApplicable`) is the verdict of a lifecycle call, where the caller's own
cancellation throws. `IndexScanOutcome` (`Succeeded`, `Failed`, `Cancelled`) is the last value on a scan's progress
stream, where nothing can be thrown to the listener.

**Reason (written by the implementation, not the owner's words):** each enum has one value the other can never produce, so
a merged enum would give every reader a case that cannot happen.

**Revisit only if:** one of the two comes to produce the other's distinct value.

## `BrokerSession.Connected` and `BrokerDiagnostics.Enable` stay public

**Decision (owner ruling 2026-12-27, API walk stop 5, [issue 1728](/schoen/MFTLib/issues/1728)):** asked "Does stop 5 stand
with `Connected` and `BrokerDiagnostics.Enable` kept?", the owner answered "yes".

**Reason (written by the implementation, not the owner's words):** `Connected` is the only signal that the elevation prompt
was accepted; git-wizard's startup progress and file-wizard's record of a live broker use it. `Enable` lets an
application turn tracing on and choose the log folder, where the alternative is setting an environment variable on its
own process.

**Revisit only if:** another public signal reports the accepted prompt, or no application turns tracing on itself.

## Journal growth keeps every refusal reason

**Decision (owner ruling 2026-12-27, API walk stop 6, [issue 1728](/schoen/MFTLib/issues/1728)):** asked "Does stop 6
stand entirely as it is, with both `NonPositive` reasons kept?", the owner answered "yep". The two are
`JournalGrowthTargetRefusalReason.NonPositiveRetentionSize` and `NonPositiveAllocationDelta`. Owner, on
deleting them as unreachable: "This feature has been rather unpredictable so it may be wise to cover our bases here"

**Reason (written by the implementation, not the owner's words):** the local journal read cannot produce the two values, but
no test proves that a report delivered by the broker cannot, and a named reason is safer than a growth target built from
such numbers.

**Revisit only if:** the broker's report is validated and tested so that neither number can reach the projection.

## The three `InUse` values and every `BlockValidationResult` value stay

**Decision (owner ruling 2026-12-27, API walk stop 7, [issue 1728](/schoen/MFTLib/issues/1728)):** asked "Does stop 7 stand as
it is, with the three `InUse` values and the nine `BlockValidationResult` values kept?", the owner answered "yep makes
sense".

**Reason (written by the implementation, not the owner's words):** `RootFailureKind.InUse`, `CachedBlockAvailability.InUse` and
`CachedBlockDeletionOutcome.InUse` are one lock contention seen by an open, an inspection and a delete, each on its own
result type. `BlockValidationResult` is the only clue to why a cache was rejected, and both consumers print it.

**Revisit only if:** two of those operations come to share a result type, or the consumers stop reporting why a cache was
rejected.

## Watch catch-up progress belongs to the versioned watch status

**Decision (owner ruling 2026-12-28, [catch-up progress issue](/schoen/MFTLib/issues/1755)):**
"Yes, report progress": "Add catch-up progress to the public surface now and show it in file-wizard."

The implementation adds `RootWatchStatus.CatchUpFraction`, available through `Status.Watch` and `WatchChanged`.
It reports throttled USN distance through watch replay to the tip sampled at start. The terminal sample of `1.0`
precedes the caught-up marker, which completes `WaitForCatchUpAsync` and separately produces the
`WatchState.CaughtUp` event. The consumer measures its own elapsed time across the wait.

**Reason:** file-wizard needs a percentage to show during long replays and to account for their time. The fixed
journal tip gives it a stable target, and the existing versioned event already orders replay, completion and faults.
This covers progress in the [catch-up work](/schoen/MFTLib/issues/1753); the separate file-wizard pin bump owns
desktop and CLI presentation and timing.

**Revisit only if:** a consumer needs to measure a different replay phase or a measure other than USN distance
and consumer-measured elapsed time.

## Watch events and faults carry the receiving view's RootKey

**Decision (agent decision 2026-12-30 under the standing 0.3 rule, not an owner ruling on this question;
[issue 1781](/schoen/MFTLib/issues/1781)):** `WatchChange.Root` and `WatchFault.Root` are a `RootKey`, equal to the
`RootStatus.Root` of the index that raised the event. Indices sharing one volume scan each receive their own root,
in the event and in its fault. Neither record carries a `VolumeKey`; a consumer that needs the volume reads
`RootStatus.Volume`, which is fixed at open and non-null for every root that can raise a watch event.
`JournalCheckpointLoss.Volume` stays a `VolumeKey`: it reports one NTFS volume's journal. The owner's standing rule
behind taking this in 0.3: "Nothin but cross-platform FastFileIndex work goes in after 0.3".

**Reason:** a walked directory, an unlettered mount and a non-Windows volume cannot supply a drive letter, so a
letter on the event would have to be reshaped when such a root can be watched. Keeping both would name one source
twice. file-wizard keys its watch state by `RootKey`, and a letter did not match the key of a directory root.
git-wizard already binds each index's root to its handler.

**Revisit only if:** an event must be reported that belongs to no index's root.

## Disposal does not wait for `FileEntry` property reads

**Decision (agent decision 2026-12-30, not an owner ruling, [issue 1782](/schoen/MFTLib/issues/1782)):** the caller stops
its readers before the last `DisposeAsync`; MFTLib adds no mechanism for a property read that overlaps it. The contract
is in [query lifetime](query-lifetime.md), "Shutdown order".

**Reason:** the overlap crashes the process, and each mechanism tried costs more than stating the order. A stress program
read `Path` without pause while indexes were opened and disposed, up to 1,000 times per child process:

| Design | Children crashed | Read cost | Why declined |
|---|---|---|---|
| None (shipped) | 19 of 20 with 1 reader, 20 of 20 with 4 and with 16 | none | accepted, with the shutdown order documented |
| Each read marks its thread; disposal waits | 0 of 10 with 16 readers | about 2 ns per getter: `Size` 6.8 to 8.9 ns, a mixed loop 34.7 to 41.4 ns | the ruling against a cost on each read ([replaced copies](#a-replaced-block-copy-is-released-once-nobody-reads-it)) |
| The finalizer unmaps, disposal only closes the files | 0 of 10 with 1 reader and with 16 | none above noise | the file cannot be truncated or opened without write sharing until a collection; 35 of 3,250 index and block tests failed |
| Disposal forces a collection and checks a weak reference | not built | none expected | generation 0 does not see the mapping; a full blocking collection took 1.8 s with 4.5 GB live, and a paused reader still holds it |

**Revisit only if:** a consumer cannot stop its readers before disposal, or .NET gains a way to wait for running readers
that costs a read nothing.

## Every hard link is a row

**Decision (owner rulings 2026-12-30 and 2026-12-31,
[issue 1823](/schoen/MFTLib/issues/1823)):** the index holds one row per hard link for NTFS, in 0.3.

- Every link is a visible row: queries return it and it appears in its folder. A query returns one row per link by
  default; `SearchQuery.OneRowPerFile` returns one row per file for callers that count or hash.
- Each link is a full row with its own copy of the file's data.
- A write to a file with several links raises one `Modified` per link.
- `LiveFileCount` counts a linked file once, however many links it has; `LiveRowCount` counts names.
- file-wizard and git-wizard folder sizes count a linked file once per folder.

**Reason:** the extra rows are "data we'd been erroneously throwing away the whole time", so they are not counted as a
cost of the change; a hidden side list of names was offered and declined. The alternative layout of one file row plus
small name entries (size and timestamps held once, a hop from each name to its file) was offered and declined: "stay with
full rows". Every path of a written file changed and consumers filter by path, hence one `Modified` per link. `LiveFileCount` measures files independently of the number of paths, while `LiveRowCount` measures
the names a user can browse. Counting a linked file once per folder is what `du` does.

**Revisit only if:** the owner reopens one of these.

## A handle on a hard link reads the file's reference from the link entry

**Decision (agent decision 2026-12-31, not an owner ruling, [issue 1823](/schoen/MFTLib/issues/1823)):** `FileEntry` stays
16 bytes. A handle on a link row holds the slot's reuse counter. A query handle reads the file's record and sequence
numbers from the link entry when `RecordKey`, `Open` or an inline content read needs them, and throws
`InvalidOperationException` from `RecordKey` once its link slot is reused; a handle minted for a `FileChange` on a link
row pairs its root block reference with the file's record and sequence numbers captured at the mutation, so
`FileChange.Entry.RecordKey` keeps the record-row promise after slot reuse without growing `FileEntry`.

**Reason:** a link row's index is its slot, and a 16-byte handle has no room for the file's numbers. Holding them inline
made the handle 24 bytes, which raised the allocation of a 2-million-row `Search` from 185 to 278 MB and its time by
about a third, on every block, linked or not. Query handles need no extra allocation because the entry of a removed link
keeps its numbers until the slot is reused; change events already allocate `FileChange`, so pairing the handle's root
block reference with the captured file reference keeps `FileChange.Entry.RecordKey` readable across slot reuse, growth
and rescans until index disposal.

**Revisit only if:** a consumer must read `RecordKey` on a query-minted link handle after its link slot was reused.
