# Architecture contracts

## MFTLibNative (C++ DLL)

### Parsing, threading, and record geometry

Core NTFS MFT parsing logic with multi-threaded parallel fixup+parse and double-buffered I/O. Parses
are thread-safe and re-entrant: concurrent parses share no mutable state except the test-hook
observation, which each parse replaces once, when it finishes. The test hooks are process-global, so
a test reading `GetChunkThreadCounts` or arming a failure injection owns the process while it runs.
MFT record geometry (a power-of-two record size from 512 to 65536 bytes, validated in `ntfs.h`) is
detected at runtime rather than assumed - `FSCTL_GET_NTFS_VOLUME_DATA` for a live volume, record 0's
header for an exported file.

### Volume I/O and alignment

Every `ReadFile` or `pread` of a volume or image handle goes through `Read` in
`mft/mft.ntfs_io.cpp`, except the boot sector read that sizes records off Windows
(`ReadBootSectorRecordSize`, a `pread` of a file descriptor, which asks no alignment). Before the
platform read, `ReadAt` makes one call into the test hooks (`ConsultVolumeReadHooks`,
`core/test_hooks_volume_reads.cpp`): an injected read failure, a read the
`SetVolumeAlignmentOverride` alignment refuses, or the in-memory test volume that
`SetVolumeMemorySource` armed for that handle decides the read there; an in-memory volume takes its
record size from its boot sector unless `SetVolumeRecordSizeOverride` is armed, so the volume parser
tests parse byte images without writing files.

`Read` keeps the alignment a noncached volume handle may require (Windows may open a volume handle
noncached even without `FILE_FLAG_NO_BUFFERING`). `OpenRawVolume` takes the logical sector size for
offsets and lengths and the larger of the logical and physical sector sizes for destination
addresses from `IOCTL_STORAGE_QUERY_PROPERTY` (`StorageAccessAlignmentProperty`); where that query
does not answer (an image file handle fails it), the file system's sector size from
`FSCTL_GET_NTFS_VOLUME_DATA` for offsets and lengths and the physical sector size from the
`NTFS_EXTENDED_VOLUME_DATA` that call returns after it for addresses (the logical size when the
extended data is absent or implausible); where neither answers, and off Windows (a file descriptor
read with `pread`), no alignment.

A read whose destination, offset or length breaks the alignment reads the whole sectors around it
into a bounce buffer and copies the asked-for bytes out. The scan's chunk buffers, the layout's boot
sector, record and attribute list buffers and the inline reader's scratch buffer are page-aligned
(`big_allocate`, `AlignedBuffer` in `core/platform.h`), so a read into them whose offset and length
are sector multiples lands there directly when the address alignment is at most a page, and goes
through the bounce buffer otherwise. The `SetVolumeAlignmentOverride` test hook arms a sector size
for offsets and lengths and a memory size for addresses, and fails every read breaking them, and
`GetBouncedVolumeReads` counts the reads that went through the bounce buffer.

### Compact ABI and streaming parse

Results cross the P/Invoke boundary through compact ABI version 19 (`MFT_NATIVE_ABI_VERSION`):
52-byte `MftCompactEntry` rows with int64 size at offset 32, int64 modified time (FILETIME) at
offset 40, uint16 sequence number at offset 48, and uint16 parent sequence number (the sequence the
record's name stores in its parent reference) at offset 50, plus separate UTF-16 string pools. Flags
bit `0x8000` marks an unknown size. The parser emits each record's own name and parent reference and
resolves no paths; `mft_api.h` pins the row layout with static asserts.

A whole-result parse merges every slice into one `MftParseResult`; a streaming parse
(`ParseMftRecordsStreaming`, `ParseMftDumpInputStreaming`) hands each chunk's slices, in record
order, to an `MftParseSink` on the calling parse thread as soon as the chunk is parsed, then one
last slice of the bases whose only non-DOS name lives in an extension record, then the extension
data sizes (18-byte packed `MftExtensionDataSize`), and returns a result with no entries. A sink
function that returns nonzero stops the parse, which reports cancelled. A dump chunk of at least 16
MiB is read as up to eight concurrent parts, each through its own handle on the same open file
(`reopen_read`), because a synchronous handle serializes the reads issued through it.

### Every name of a file

A scan gives each file one row under one name. A streaming sink with a `links` function asks for
every name: the file's entry keeps the name a one-name scan gives it, and each other non-DOS
`$FILE_NAME` arrives as one 30-byte `MftCompactLink` (record, sequence, parent reference and name),
once per file, parent and name, with its stride passed beside each delivery. The further names of a
base record follow the slice that carries its entry; after the slice of nameless bases come the
extension data sizes, then the names held in extension records, in batches of at most 16,384. A
whole-result parse never gives links. The record scan is instantiated once for each mode, chosen per
slice, so a one-name scan has no every-name code in its record loop.

Extension names are copied into name pools, not one allocation each. Each parse worker appends to
its own slice's pool; the calling parse thread, the only writer of the one shared pool, appends each
slice's pool to it after the workers have joined, so no lock is needed. The pool dies with the parse,
cancelled or not.

The option is internal (`MftScanOptions.LinkRowSink`) and no production scan sets it.
`MftLinkRowWriter` hands each link to the sink once its file's row is complete (extension data sizes
applied), and drops a link unless that row is in use with the same sequence number.

### Inline content

`OpenMftInlineReader` (a volume or image handle), `OpenMftFileRecordReader` (a mounted volume, Windows
only) and `OpenMftDumpInlineReader` (an opened dump) build a reader of specific MFT records, `ReadMftInlineContent` answers an ascending array of
`MftInlineRequest` (record number, expected sequence number, kind, outcome and the content's place
in the caller's buffer), and `CloseMftInlineReader` frees it.

Every request of one call asks one kind (a mixed or unknown kind fails the call):
`MftInlineKindContent` judges the resident `$DATA` as below, and `MftInlineKindFileName` returns the
8-byte parent file reference and the UTF-16 name a scan gives the file, by the scan's own rule
(`ScanRecordName` over `ScanRecordAttributes`: the first non-DOS `$FILE_NAME` of the in-use base
record or, when it holds none, the first in `PrecedesLink` order, lowest parent file reference then
lowest name, of those its extension records hold). A resident `$ATTRIBUTE_LIST` names those records;
each that is in use and refers back to this base incarnation is read on its own into a second scratch
buffer. For a nonresident list the mounted record reader asks NTFS for the file's links instead, and
the same order picks among them. The answer is `MftInlineSuperseded` as for content, and
`MftInlineUnreadable` for every other shape, including an extension record itself, a malformed
attribute list, a failed extension read or link query, and a nonresident list met by a volume, image
or dump reader, which has no mounted file system to ask; the broker's watch asks it of hard-link changes
([watch protocol](broker-lifetime.md#watch-protocol)).

A volume reader open reuses the layout discovery of the parse (`LoadVolumeLayout`: boot sector, record 0,
its attribute list) and keeps the validated `$MFT` runs and record count for that reader; a dump is one segment.
A mounted record reader (`mft.inline_records.cpp`) reads no volume bytes: it asks NTFS for its current copy of
each wanted record with `FSCTL_GET_NTFS_FILE_RECORD`, one call per record and none for the gaps between them,
so an answer includes changes not yet on disk. The call answers for a record that is not in use with the nearest
lower one that is, so the reader compares the returned record number and treats any other number as a free slot;
the expected sequence number then tells a reused record. Extension records are followed through the same call.
A nonresident `$ATTRIBUTE_LIST` is never read from its clusters, which hold only what NTFS has written to disk.
`FSCTL_QUERY_FILE_LAYOUT`, limited to the one file reference and to names, returns every link with its parent
reference from NTFS's current state and opens no file. Its buffer starts at 64 KiB and doubles up to 1 MiB while NTFS
reports it too small; a file has at most 1,024 links. An answer without the file is `MftInlineSuperseded` only when
the record, read again, is free or carries another sequence number.
NTFS returns records with their update sequence array already applied, and the reader never applies it again. The
broker's watch holds one volume handle for these reads and creates one reader per hard-link batch, because the
record count is a snapshot. A raw read call coalesces wanted records into reads that stay inside one segment, bridge gaps of at most
64 KiB (`kCoalesceGapBytes`) and span at most 8 MiB, so a sparse request reads little of the MFT and
a dense one reads it in bounded pieces. Each lookup finds a record's segment by a binary search of
the sorted segments, so one lookup examines at most ceil(log2(runs + 1)) segments whatever the
call's start index (`GetInlineSegmentProbes` counts them for a test that armed
`SetInlineSegmentProbeCounting`; unarmed, a lookup counts in a local and writes no shared state).

The bound is per lookup, not per call: a call makes one lookup per candidate group it meets before
its one group read, because a record that straddles two runs or lies outside every run is answered
`MftInlineUnreadable` without I/O and the call goes on; a repeated request for the record just found
straddling is answered without another lookup. That work is linear in the requests a call answers,
each costing at most one logarithmic lookup and no I/O.

Every record is untrusted: the FILE signature and update sequence array (a slot that is zero-filled
throughout is free; any other bad signature or fixup, including a zeroed signature on a record with
other nonzero bytes, is `MftInlineUnreadable`), the in-use flag, the expected sequence number (a
mismatch is `MftInlineSuperseded`), a zero base reference, a file rather than a directory, no
`$ATTRIBUTE_LIST`, no reparse point (a `$REPARSE_POINT` attribute or `FILE_ATTRIBUTE_REPARSE_POINT`
in `$STANDARD_INFORMATION`), exactly one unnamed `$DATA`, and that `$DATA` being resident with
attribute flags zero; a value whose offset and length do not lie inside its attribute and the record
is `MftInlineUnreadable`, every other shape that is not a plain resident value is
`MftInlineNotInline`, except a nonresident `$DATA` header too short to hold its fields, which is
`MftInlineUnreadable`. The sequence number is compared at its full 32-bit width.

A record number at or past the end of the MFT is superseded without a read, and a record's answer
never depends on which records share its read: a complete group read is the one read, a short one
answers the records it delivered whole, every other record of a short or failed group is read again
on its own (one bounded read each, cancellation observed before each), and of those records only one
whose own read also fails or comes up short is `MftInlineUnreadable`. A call makes at most one group
read plus at most 256 of those single-record rereads (`kMaximumRereadsPerCall`), fills at most the
caller's buffer (at least `MFT_INLINE_MINIMUM_BUFFER_BYTES`) and reports `nextRequest`, so the
caller resumes and sees each call's answers as it returns.

A call that stops at the reread limit, or at the buffer limit with an unfinished short or failed
group, also reports `salvageEnd`, the end of the failed group's requests, and the caller hands it
back as the next call's `salvageEnd` (zero for none; the reader keeps no state between calls): that
call skips the group read and rereads each record from `nextRequest` below `salvageEnd` on its own,
so a failed group read is never repeated and a record's answer is the same however many calls it
takes ([broker liveness](broker-lifetime.md#inline-content-protocol)); a `salvageEnd` that is
nonzero and not above `startIndex`, or above `requestCount`, fails the call as invalid arguments,
and any other value is trusted like `startIndex`; the call from `startIndex` 0 checks the whole
array's order once (linear in the batch), and a group never takes a record below its predecessor, so
every record is answered from inside the bytes its group read; cancellation
(`MftParseControl::cancelRequested` and the cancel-check test hook) is observed before each read. A
reader is used by one thread at a time and borrows the handle or dump input, which outlive it.

## MFTLib (C# Library)

Managed wrapper with P/Invoke interop. The `MFTLib.Index` namespace provides a substrate-neutral
columnar block format and query engine; see `docs/index-format.md`.

### Volume keys

`VolumeKey` owns an ASCII letter, normalizes it to upper case once, and converts implicitly from
`char`, with no string conversion. `VolumeKey.TryParse(string? text, out VolumeKey result)` accepts
a trimmed ASCII letter, an optional colon, and an optional final slash or backslash, returning a
normalized key. Invalid input returns false with the default key. `RootKey` is what the index holds:
a `VolumeKey` or a normalized directory path (`RootKey.FromDirectory`, `RootKey.TryParse`), widened
implicitly from `VolumeKey`, with `TryGetVolume` for volume-only boundaries and no `Letter`. A
directory path whose normalized text normalizes again to something else is refused: on Windows
`...\dir \` would otherwise become `...\dir `, which opens the sibling `dir`. A name ending in a
single period before a separator (`...\dir.\`, `...\dir.\sub`) is refused too, because Windows drops
that period. A path with no trailing separator is read as every Windows program reads it, so
`...\dir ` still names `dir`.

The extended-length form `\\?\C:\...\dir ` names such a folder. At open every directory root becomes
its final path, links followed; one that normalization would rewrite, or that contains `~` (which
`Path.GetFullPath` would query the file system to expand), is read from the host in its
extended-length form (`PlatformFinalPath.ToHostPath`), so a link to such a folder, or a link or 8.3
name above it, reaches the real folder through the MFT or a walk alike. Entry paths have one form
whichever way the root was named and produced: a drive or share path without the `\\?\` prefix, and
the drive letter as Windows reports it, so `\\?\c:\...\dir ` renders `C:\...\dir \...`. A root whose final
path cannot be resolved and that only a device path names (`\\?\Volume{...}\...`) keeps its prefix, which
is part of the path. `Find`, set containment and `IndexScanProgress.CurrentDirectory` use that form;
pruned paths compare names as spelled, with or without the prefix. Existing 8.3 names in the configured root and
pruned paths are expanded with or without the prefix; a prefixed path's relative segments and forward slashes remain
literal. `FileEntry.Open`, `OpenStream` and the walk's
directory reads add the prefix again where it is needed; a consumer that opens a rendered path itself
must do the same. The key, and so `RootStatus.Root`, keeps the path as named.

The open derives the containing volume's full serial (zero when unreported) of a walked folder. `Letter`
and `ToString()` reject the invalid default key, as do index operations, cache selections and
key-bearing record initializers.

Public key members are `Root`. Each lifecycle verb on `FileIndex` acts on its single root and
returns one `RootOperationResult`. Volume identity remains `VolumeKey` through local-volume sources
and broker clients, hosts, and channels; a directory key on an eligible volume is a view of the
volume's MFT block and reaches volume boundaries through the volume it resolves to. Cache filenames
derive from the block's root at the cache boundary: an MFT block, and so every view of it, is named
for its volume; a walk block for its own root key. Volume-bearing broker control requests encode one
uppercase ASCII character as two UTF-16LE bytes. `MFTUtilities.GetVolumePath(VolumeKey)` is the
single raw device-path formatter used by volume opens and NTFS sizing queries.

### Scan and view ownership

Each `FileIndex` owns one `IndexView`. Eligible live MFT views with the same source instance,
volume, serial, normalized cache directory and tag attach through `VolumeScanRegistry` to one
`VolumeScan`. Walks, dumps and roots ineligible or missing at open own private scans.

A scan is eight classes. Each of their mutable fields has one owner, and another class changes it
only through the owner's members. The caller of a member whose name ends in `Locked` holds the scan's
`StateLock`.

| Class | Job | Mutable state it owns |
| --- | --- | --- |
| `VolumeScan` | Runs the operations that replace the block (open, rescan, retry), commits their result, attaches views, reports status and closes the scan. | the settle run, the pending and running rescans and their drains, the teardown task |
| `ScanContext` | Holds what the parts share: the inputs, the three locks, the closing signal, the attached views and the fan-out of diagnostics and progress to them. | the closing flag, the view list, the scan progress order |
| `ScanBlock` | Owns the published block and is its only writer: journal batches, growth and the block's part of a commit. | the published block and its facts, the scan failure, the blockless state, the checkpoint report, the lost catch-up count, the production marker, the retired blocks, the last growth flush |
| `BlockProduction` | Produces one unpublished block from the MFT or a walk. | none |
| `ScanWatch` | Runs the one watch: start, pump, stop, the derived state and the events. | the current and retiring watch instances, the instance numbering, the failure message, the noted state, fraction and version |
| `WatchCatchUp` | Checks and refuses unresumable checkpoints, tracks lost-catch-up retries and failed starts without an instance, and resolves catch-up waits between instances. | the restart catch-up waiter, the refused or failed start, the retried lost catch-up |
| `WatchRequests` | Records who wants the watch, which starts are pending and which fault each view has outstanding. | the request map, the joinable start attempt, the per-view fault and drain records |
| `WatchRecovery` | Runs at most one automatic recovery, with its retry pauses and volume-arrival revival. | the recovery ticket and its phase, the recovery completions, the recovery given up on an absent volume, the arrival subscription |

The per-view records stay on `IndexView`, so a detached view stays collectable.
`WatchRequests` is the only class that assigns them.

Who calls whom:

- `FileIndex` and its view call `VolumeScan` to open, rescan, report status and dispose, and
  `ScanWatch` to start, stop, wait for catch-up, report watch capability, deliver changes and
  withdraw a departing view. Root queries read `ScanBlock`'s blockless state, and a direct journal
  apply (test access) calls `ScanBlock.ApplyBatchAsync`.
- `VolumeScan` calls `BlockProduction`, `ScanBlock` and `ScanWatch`. It never calls
  `WatchCatchUp`, `WatchRequests` or `WatchRecovery`.
- `ScanWatch` constructs `WatchCatchUp`, `WatchRequests` and `WatchRecovery` and is their only caller.
  It calls `ScanBlock` to apply a batch, to record a live-watch checkpoint loss and to read the block.
- `WatchCatchUp` reads `ScanBlock` and calls none of `ScanWatch`, `WatchRequests` or `WatchRecovery`.
- `WatchRecovery` calls back into `ScanWatch`, and runs the scan's own rescan through a delegate
  that `VolumeScan` passes to `ScanWatch`.
- `ScanBlock` never calls the watch. A batch brings its own check of whether its watch still runs,
  and its own delivery for changes applied before a growth parks.
- `BlockProduction` calls none of the other classes except `ScanContext`.

One `RecoveryTicket` passes between three of them: `WatchRecovery` creates it, `VolumeScan` marks
on it that the rescan produced no block, and `ScanWatch` retargets it at the commit and marks a
restart failure it has already reported.

Who takes what:

| Class | `LifecycleGate` | `WriteGate` | `StateLock` |
| --- | --- | --- | --- |
| `VolumeScan` | open, rescan, close | attach, commit, close | yes |
| `ScanBlock` | never | begin production, apply a batch | yes |
| `ScanWatch` | consumer start | never | yes |
| `WatchRecovery` | each recovery attempt | never | yes |
| `WatchCatchUp` | never | never | ended-watch cursor snapshot; otherwise the caller holds it |
| `WatchRequests` | never | never | the caller holds it |
| `ScanContext` | never | never | view list only |
| `BlockProduction` | never | never | none of its own |

The order is `LifecycleGate`, then `WriteGate` or a view's `DeliveryLock`, then `StateLock`.
`WriteGate` and `DeliveryLock` are never held together, and no gate or `DeliveryLock` is taken
while `StateLock` is held. `DeliveryLock` is private to `IndexView`.
[Watch lifetime](watch-lifetime.md) says which steps each acquisition covers.

`CanonicalCacheSlot` is shared by two of the classes. `VolumeScan` creates it and uses it at open,
to take or give back ownership around a rescan, and at close. `ScanBlock` uses it to begin and
abandon a production, to grow the block and to give up ownership when a root's scan leaves it with
no block. The slot owns the owner lock and the cache file operations, except the two renames that
move a grown watch block into place, which stay in `ScanBlock`. Its handle lock comes after the
lifecycle gate, write gate and `StateLock`; the handle lock's sections only read, set or dispose the
owner handle, with diagnostics and hooks outside those sections.

Each view owns its resolved root, RootBlock handle, borrow counter, disposal token, watch request,
outstanding fault and event-delivery gates. A RootBlock reaches one MappedBlock and its view's
borrow counter, not the index. Publication builds bindings under the write gate and swaps the scan
and all view handles under StateLock. A failed replacement preserves the published block.
Last-detach teardown drains scan work and mappings before releasing canonical ownership; a same-key
reopen waits for that closing owner. See
[volume scan sharing](api-decisions.md#volume-scan-sharing).

### Public queries and FileIndexSet

`FileIndex` is the public surface; the bodies of its query members live in the internal
`IndexQueries` and those of its inline content members in the internal `IndexInlineContent`,
each reached by a one-line forward.

`FileIndex.Search` materializes `FileEntry` values, `Enumerate` streams them for LINQ, and
`EnumerateRows` provides ref-struct `IndexRow` views with span names, sizes and flags for whole-root
passes that retain few rows. `FileIndex.RootEntry(CancellationToken = default)` returns the root
`FileEntry` of that index. `FileIndex.ReleaseResidentPages()` is the consumer's explicit, advisory
call that drops the index's mapped pages from the working set; MFTLib never trims on its own
([contract](query-lifetime.md)).

#### Inline content reads

`FileIndex.ReadInlineContentAsync(entries, handler,
cancellationToken)` reads the resident `$DATA` of small files on demand and lends each answer (`InlineContentResult`: `Index`, `Outcome`, `Content` span) to an `InlineContentHandler`
([rulings](api-decisions.md#mftlib-returns-file-bytes-the-consumer-hashes-them)).

Under a snapshot borrow it validates entry ownership, maps each entry to (row index = record number,
sequence number) and answers a deleted or superseded entry `Superseded` and a directory `NotInline`
without I/O; when other entries need a read, those answers wait for the reader's first answer, so a
source refused at its open or identity check before the first answer calls the handler for nothing
(a direct or dump read checks once, before that answer; a broker read checks again per chunk of
record reads ([chunking](broker-lifetime.md#inline-content-protocol)), so a later chunk's refusal
fails the call after the earlier chunks' answers, which are a prefix of the reads in record order
rather than of the caller's entries), while a record whose own read fails after the source opened is
answered `Unreadable`, even when every requested record fails.

It captures the block's `DumpInlineContentReader` (which holds open the dump file the block was
parsed from until the block is released, and is leased for the read) or the live source's
`VolumeInlineContentReader` under the borrow, then reads the sorted requests after releasing it
(every reader answers with a request's index within the requests it was handed, and only the call's
own position map turns that index into the caller's position), and checks cancellation once more
before reporting success. `BrokerSession.CreateIndexSource` sources carry a
`BrokerInlineContentReader` that chunks the requests onto broker volume channels
([protocol](broker-lifetime.md#inline-content-protocol)). `FileIndex.CanReadInlineContent` exposes
the same current-block reader test without performing I/O, returning false for a blockless or
walk root and throwing after disposal; it makes no elevation or read-success promise.

A root with no reader (a walk, an index opened without a source, a source built without a reader)
reports `NotApplicable` for its own entries. `NativeMftRecordReader` batches at most 65,536 requests
per native call through one pinned 4 MiB buffer, and calls the native reader again from the next
unanswered request until the batch is answered; each call makes at most one group read (plus at most
256 single-record rereads of a short or failed one) and the reader passes each result's `salvageEnd`
into the next call, so a host watching for progress sees the answers of every completed call before
the next read starts; the handler runs serially on a thread-pool thread, once per input position,
and an exception it throws propagates unchanged, even when a cancellation was also requested.

#### FileIndexSet and row views

`FileIndexSet` coordinates read-only queries (`Find`, `Search`, `SearchExactNames`, `Enumerate`,
`EnumerateRows`) across a fixed ordered list of distinct-root `FileIndex` instances exposed through
`Indices`, borrowing one member's block at a time and owning no lifecycle or disposal of its
members. `FileIndexSet.SearchExactNames(names, filter)` answers several exact names in one call:
result `i` belongs to `names[i]` and, absent concurrent mutation, equals `Search` with that name and `NameMatchMode.Exact`,
borrowing each member once for all names; a filter carrying a name pattern is rejected. It exists on
the set only
([ruling](api-decisions.md#one-exact-multi-name-search-returns-per-name-lists-aligned-with-the-request)).

`IndexRow.ToEntry()` creates a handle for a retained row; `IndexRow` exposes no block layout, row
index or mapped columns. `RowScanCore` stays internal. Snapshot borrows and cancellation follow the
contract in `docs/query-lifetime.md`.

### Index namespace boundary

`MFTLib.Index` may use `MFTLib.NativeInterop` for the shared native boundary. Its dependencies on
the flat `MFTLib` namespace remain restricted to `UsnJournalCursor`,
`UsnJournalEntry`, `UsnJournalSettings`, and `UsnReason`. `NamespaceBoundaryTests` enforces the
compiled-IL rule, retains its deliberate `MftRecord` violation, and verifies the exact shared
namespace permission. Not an aislop rule: the forbidden folders share the flat `MFTLib` namespace,
so there is no `using` for an import rule to match. Growing the allowlist is a review decision. The
same test suite checks that `MFTLib.NativeInterop` does not depend on `MFTLib.Index`.

### MFT dump roots

A source built with a dump identity (`MftDumpSourceIdentity`) makes its volume a virtual inventory
with the root `dump:/{DRIVE}` (upper-case letter), rendered with `/` and read with `/` or `\`,
case-insensitive on every platform; `MftDumpPaths` owns those rules and touches no filesystem. Each
resolved root carries one internal `RootKind` (live volume, directory walk or dump). When an
`Automatic` cold open falls back from MFT to a directory walk, it changes the resolved kind to
`DirectoryWalk`. `RootBlock` preserves a supplied dump kind because the header cannot distinguish a
dump from a live MFT. For every other block, the header's producer decides live volume versus
directory walk, even when it differs from the resolved kind. A replacement walk block therefore
remains ineligible for a watch.

The three policies own root normalization, path syntax, entry-open eligibility, watch eligibility
and journal-settings eligibility. Only the live-volume kind permits a watch, which additionally
needs a watch source; a live-volume root, and a directory root that is a view of an MFT block,
permit the journal-settings query route; a root produced by a directory walk refuses it. The dump
policy skips host-root probes and refuses entry opens and journal-settings queries with
`InvalidOperationException`. Dump watch support is false; start, stop and catch-up report
`NotApplicable` with no failure.

`RootKind.PrepareOpenOptions` validates and prepares a private options record before any cache
directory work. Opening validates the options before any cache path is resolved or created: `Root`,
`CacheMode` and `CacheDirectory` must be null, `CacheTag` must be default, and `Producer` must not
be `WalkOnly`. Other values throw `ArgumentException` naming the option; every non-null cache mode,
including `Disabled`, is rejected. The index then configures the identity's one virtual volume
itself (the upper-case letter, root `dump:/{DRIVE}`, `VolumeSerial` zero, `ProducerKind.Mft`) and
opens it as `CacheMode.Disabled`, so `Status`, `RootEntry()` and the settle see it; a dump block is
never written to or adopted from a cache. `RootWatchStatus.IsSupported` is false for a dump volume
and for any volume whose source has no watch source, the same fact a watch start's refusal uses.

### MFT dump source

`MftIndexSources.FromMftDumpFile(filePath, volume)` is the only way to build a dump source. It
checks its path (`A dump file path is required.`) and rejects the default volume key, makes the path
absolute once and never opens the file; every scan and rescan opens the path anew, so a missing or
rejected dump is a `ProducerFailed` volume, or a failed rescan that keeps the last block, with the
reason in `RootStatus.Failure.Message`. `MftDumpBlockProducer` is a direct producer with no broker,
pipe or session: one `MftDumpInput` per request sizes the block
(`NtfsVolumeInformation(fileLength, recordSize)`, never the live volume sharing the letter) and
supplies every record, the shared `MftBlockScan.WriteToBlock` writes a plain `BlockFile` that writes
every record, and the block carries a zero journal cursor. Record size is 1024 or 4096 only.

`MftDumpRecordValidation` runs before the block is completed: the root row 5 must be an allocated
directory whose parent is 5 (`The dump has no valid allocated root record.`), no base record number
repeats (`The dump contains duplicate base record numbers.`), and every parent a record names fits
the planned block (`The dump contains required record numbers outside the index range.`). A record
whose own number does not fit is skipped and counted by the row writer; a record the parser omits
for a malformed attribute is not counted. Import is allocated records only. Content rejections are
`InvalidDataException`, an open failure is `IOException` carrying the platform error code,
cancellation stays `OperationCanceledException`. Every request is admitted through the same
process-wide `ParseThreadAllocator` as local-volume scans and carries its changing allowance into
the native dump parse. Completion, failure and cancellation release the registration and admit
queued scans.

### Dump files are untrusted input

Every file parse runs on one native core in `mft/mft.dump_input.cpp` (`OpenMftDumpInput`,
`ParseMftDumpInput`, `CloseMftDumpInput`, UTF-8 paths, exported on every platform; there is no other
file parse, and it never returns freed records). The file is opened once and sized, and its geometry
is read from record zero, before anything is parsed: `The dump file is empty.`,
`Invalid or unsupported MFT record size.`, `File size is not a whole multiple of record size.`. A
file cut inside its first header, a failed or short read, or a file whose length changed since the
open, fails the parse with `The dump file could not be read completely.` instead of ending it early;
an opened input protects against a replaced path, not against a writer changing the file in place.

`ApplyFixup` validates the update sequence array before reading or writing through it: the array
lies after the fixed header and before the first sector's last word, holds exactly one entry per
512-byte sector plus the sequence number, and every sector's last word equals that number. A record
that fails is never decoded; on a file an allocated one fails the parse with
`The dump contains an invalid MFT record fixup.`, on a live volume it is passed over and counted.
A live volume scan counts every allocated record it cannot decode the same way: one whose signature is
not `FILE` (such as `BAAD`), and one, base or extension, with a malformed attribute or attribute chain.
The parse reports them in `MftParseResult.omittedRecords`, and the live scan's
slice source reports that count in its completion (`MftSliceCompletion.RecordsOmitted`), which the
row writer adds to the block write's skipped count and so to `RootBlockStatus.SkippedRecordCount`,
so no record the scan cannot decode disappears without a trace. An in-use base record that decodes but has
no Win32 or POSIX name, of its own or from an extension record, has no row and is not counted. A live
volume's record zero is the exception: its decoded
`$DATA` runs locate every other record, so an invalid fixup there fails the scan with
`MFT record 0 has an invalid fixup` before any attribute is read.

These rejections set `MftParseResult.invalidInput`, which `MftResult` throws as
`InvalidDataException`; no caller classifies a failure by its text. Message buffers are UTF-16
(`MftMessageChar`) on every platform, so the managed struct layouts match the native ones on Linux.
The volume export `ParseMftRecordsWithProgress` is compiled on every platform. On Windows its handle
is a volume (or a file) and `FSCTL_GET_NTFS_VOLUME_DATA` names the record size; elsewhere its handle
is a file descriptor on an NTFS image or device and the boot sector's `clustersPerFileRecord` names
it. The `SetVolumeRecordSizeOverride` test hook wins on both, so a synthetic image parses the same
way everywhere.

The cluster size comes from the boot sector on every platform (`BootSectorBytesPerCluster`), because an
image file's handle answers `FSCTL_GET_NTFS_VOLUME_DATA` for the volume that holds the file. The
sectors-per-cluster byte counts up to 128 sectors, and from 0xF4 to 0xFF it is the negative base-2
logarithm of the count, which reaches 2 MiB clusters. Any other byte, or a size that is not a power of
two, fails the parse with `The boot sector declares an unsupported cluster size`.

The `$MFT`'s records end at the valid data length of record 0's `$DATA`, the same bound
`NtfsVolumeInformation.MftRecordCount` gives the index block's size estimate. Clusters allocated past it hold
whatever was on disk before, possibly old records that look live, so neither the scan nor the inline
reader reads a record there. A valid data length the complete run list cannot hold, or one shorter than
a record, fails the parse with `The MFT valid data length does not fit its data runs`, and an attribute
list naming an extension record past it with `MFT extension record lies past the MFT valid data`.
Record 0's first `$DATA` must be unnamed and start at cluster zero of the stream, or every record number
would be mapped wrongly; otherwise the parse fails with
`The first data attribute of MFT record 0 is not the start of the MFT`.

On a mounted volume the length in record 0 on disk can lag. Windows
[always caches file system metadata](https://learn.microsoft.com/en-us/windows/win32/fileio/file-caching)
and writes it back later, and records past the old length can reach disk before record 0 does; ntfs-3g
writes them in exactly that order
([`ntfs_mft_record_init` in `mft.c`](https://github.com/tuxera/ntfs-3g/blob/edge/libntfs-3g/mft.c)).
Bounding the scan by the lagging length would omit files created before the scan's journal cursor, which
catch-up never replays. The bound is therefore the larger of that length and the `MftValidDataLength` that
`FSCTL_GET_NTFS_VOLUME_DATA` returns in
[`NTFS_VOLUME_DATA_BUFFER`](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-ntfs_volume_data_buffer).
Microsoft documents that field only as the length of the master file table in bytes; that it is the
current valid data length is read from its name. Only a volume's own handle is asked
(`QueryMountedValidDataLength`). An image file's handle answers for the volume holding the file, and an
image of that volume carries its serial number too, so `IsVolumeDevice` asks for the volume's disk extents
([`IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS`](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_volume_get_volume_disk_extents)),
which a file's handle refuses. A slot between the two lengths whose new record is not on disk yet still
reads as whatever the disk holds there.

The runs on disk can lag as well: after the `$MFT` grows by an extent, the reported length can exceed what
record 0 on disk maps. Stopping at the mapped runs would omit the records in the new extent silently, so
`LoadCurrentMftDataRuns` reads the layout up to three times without waiting, the reported length first each
time. If the runs still fall short, the scan fails with
`The MFT extents on disk do not yet cover its valid data. Retry the scan`.

A failed or short read of an MFT batch is never taken for the end of the MFT: it fails the parse
with `The volume could not be read completely.` and no entries. The same rejection applies when
record zero's nonresident `$ATTRIBUTE_LIST` cannot be loaded, or an unnamed `$DATA` extension record
is not covered by the current validated runs or has a failed or short read. Such an extension with
wrong FILE magic, invalid fixup, or a malformed attribute chain also fails the scan with no entries
and a reason naming the extension record. Extension runs are validated before appending them or
using them for another record lookup. Bootstrap follows only unnamed `$DATA` references in ascending
lowest VCN, skips record zero and duplicate entries, and requires each followed record to be
readable and valid through the runs merged so far. It appends an extent only when the record proves to
be the one the list means, because a reused, freed or foreign record would map records to another
file's clusters. Each of these fails the scan with its own reason:

- the record is in use and its base reference is record zero with record zero's sequence number
  (`IsExtensionOf`, the check the inline reader's name lookup makes too);
- its sequence number is the one in the list entry;
- it holds an unnamed nonresident `$DATA` extent whose lowest VCN is the list entry's;
- that VCN is where the runs merged so far end, so there is neither a gap nor an overlap.

References for other attribute types or named
streams are not read because they contribute no runs to the `$MFT`'s unnamed data stream.

Every run list the bootstrap decodes (record zero's `$DATA`, each extension extent and a nonresident
`$ATTRIBUTE_LIST`) must name exactly the clusters from its attribute's lowest to its highest VCN, and
none of its runs may be sparse; a list that ends early, runs long or has a sparse run is not used, and
the scan fails. The one exception is an attribute whose lowest and highest VCN are both zero: on disk a sole
extent may leave them so whatever it maps (the Linux NTFS driver skips the comparison then too), so its
runs are used without it. The attribute list must also start at VCN zero. A nonresident list declaring more than
256 KiB, the NTFS limit, fails the scan with `The MFT attribute list is larger than NTFS allows`, and
the walk over the extension records it names checks the caller's cancellation before each one.

### Extension data sizes

The native scan collects unnamed `$DATA` sizes from allocated extension records, using only the
nonresident extent whose lowest VCN is zero or a resident value. A resident value, in a base or an
extension record, must lie past the attribute header and inside its attribute; otherwise the record is
malformed and gives neither a row nor a size. After all slices and read chunks
merge, it fills size-unknown non-directory base rows whose sequence number matches the extension's
base reference. Known sizes are preserved; freed, stale, named-stream and malformed extensions
cannot donate sizes. A whole-result parse finishes this fix-up before managed code reads its first
record. A streaming parse delivers the sizes after its last slice, and the row writer applies each
one to the row it names under the same rule once every row is written
(`BlockWriter.TryApplyScannedDataSize`). Journal hydration keeps its existing unknown sizes.

### Cache directory ownership

Cached opens require an explicit nonblank application-owned `FileIndexOptions.CacheDirectory` and a
non-null `FileIndexOptions.Root`. Missing configuration throws `ArgumentException` before directory
creation. Cached opens resolve the directory to a full path once. The file block store and
`CacheDirectory.EnsureCreated(path)` share the code that creates or reprotects the directory:
current user and SYSTEM only with inheritance blocked on Windows, owner-only `0700` on Unix.
Applications call it explicitly before writing their own sidecars independently of an open; it
returns the directory's `DirectoryInfo`. See
[block ownership](block-ownership.md#preparing-the-cache-directory), which also states what an open does
with a directory that cannot be created or secured.

`CacheMode.Disabled` opens use temporary blocks and ignore supplied cache paths without resolving or
creating them. Dump sources require null `CacheMode` and `CacheDirectory` and default `CacheTag`. An
unset `CacheMode` resolves to `Persistent`, or to `Disabled` for a dump source; `ExistingOnly` and
`Persistent` both require the directory. Watch defaults to
`<user profile>/.MFTLib.Sample.Watch/cache`, one folder for every root and scan shape, used for
production and cache inventory/deletion. Without a profile, it requires `--cache-directory`. Direct
opens `CacheMode.Disabled`.

### Consumer cache identity

`FileIndexOptions.CacheTag` carries an opaque four-ASCII-character code plus a `uint` version;
default is all zeros and compares exactly, not as a wildcard. The tag carries only meaning the
consumer owns. The block stores the two values at offsets 80 and 84 in a 132-byte declared header,
and the block's root key text (the volume letter or the normalized directory path) in page 0 after
it. The volume serial is the full 64-bit serial the file system reports, resolved once per open
without elevation, stored at header offset 16 and written in the file name as sixteen hexadecimal
digits; every comparison uses all 64 bits. The cache file name derives from the key and that serial,
and a block whose name is not the one its stored key derives is invalid and cold-scans. Old-format
blocks cold-scan once. Mismatches report `WrongCacheTag` and cold-scan; a cache-only open fails with
`RootFailureKind.CacheIdentityMismatch` and leaves the block in place. Both emit stored/requested
tag diagnostics.

### Scan-shape identity

The library compares the options that shape a block's rows itself. Offset 88 stores a 64-bit scan
shape, the first eight bytes of SHA-256 over a canonical encoding: `MftScanOptions.IncludeFreed` for
an MFT block (the index reads `IncludeFreed` from an internal flag on the source), and
`FileIndexOptions.DirectoryWalk` (`PrunedDirectoryNames`, `PrunedDirectoryNamePatterns` by pattern
text and `RegexOptions` without `MatchTimeout`, `PrunedDirectoryAttributes`, `PruneDotDirectories`
and the `PrunedDirectoryPaths` within that root's directory) for a walk block. For an
aliased root, configured-root pruned paths are rebased onto the resolved final directory before the
shape is computed. Every producer writes every eligible record; the walk records but does not enter
a pruned directory.

Warm start compares the shape after the cache tag: a mismatch reports `WrongScanShape`, deletes the
block under its owner lock and cold-scans, and a cache-only open fails with
`RootFailureKind.CacheIdentityMismatch` and leaves the block in place. The index passes the expected
shape in the produce request; a producer returning another shape fails the root. The shape has no
public accessor. Offset 96 stores the walk's access-denied subtree count, so a warm start reports
it. `InspectCached` reports tags on available blocks. Tags are initialized before completion; the
internal MFT producers copy `request.CacheTag` into creation options, and the built-in broker
adapter forwards it automatically. `CacheTag` has no public component accessors: consumers construct
and compare whole tags, and `MFTLibTestExtensions.SyntheticCacheTag` reads the components for policy
tests. See `docs/index-format.md` for the contract.

### ABI versioning

`MFTLibNative.EnsureCompatibleNativeAbi()` checks the native ABI version before each volume parse
and each dump open, and `MftResult`'s constructor checks the entry stride of each result; both throw
`InvalidOperationException` immediately on a managed/native mismatch instead of decoding mismatched
memory. `MftDumpInput.Open` makes the same check before it opens a file.

### Native export header

`MFTLibNative/mft_api.h` declares every production C-linkage export, with the USN read/watch exports
guarded by `_WIN32`. The volume and dump parse exports take a `MftProgressCallback` and a
`callbackContext` pointer; the callback receives that context unchanged with `recordsScanned`,
`totalRecords` and `elapsedMs`. Progress runs synchronously on the calling parse thread after each
merged chunk. The managed side passes one `[UnmanagedCallersOnly]` trampoline and a `GCHandle` to
the caller's `IProgress` as the context (`NativeProgressRegistration`), so every parse import is a
blittable `LibraryImport` and no delegate has to be kept alive. Native and managed binaries are
built and deployed together from the same revision under ABI version 19.

### Native parse demo

`NativeParseDemo/main.cpp` is a C++ program of under a hundred lines that includes only
`MFTLibNative/mft_api.h` and walks a dump with the whole-result parse: it compares
`GetMftNativeAbiVersion()` with `MFT_NATIVE_ABI_VERSION`, opens the file with `OpenMftDumpInput`,
makes one `ParseMftDumpInput` call, checks `entryStride` against `sizeof(MftCompactEntry)` before
reading a row, prints the total and used counts and the first five rows (record number, parent
record number, size and name), reports a failure from the result's `errorMessage` (UTF-16 units,
converted to UTF-8 for printing), and ends with `FreeMftResult` and `CloseMftDumpInput`, after which
no row or name may be read. Names are slices of the native-owned string pool, so the demo prints
them before the free. It defines `EXPORT` as `dllimport` on Windows before the include, the header's
own hook for a consumer. Exit codes: 0 success, 1 failure, 2 usage. The demo takes its path as the C
`main` receives it, so on Windows with a non-UTF-8 ANSI code page the path must be ASCII.

`NativeParseDemo.vcxproj` builds it into `x64/<Configuration>` beside `MFTLibNative.dll`
(`scripts/build-windows.ps1`); `NativeParseDemo/CMakeLists.txt` builds it beside
`libMFTLibNative.so` with an `$ORIGIN` run path (`scripts/build-linux.sh`,
`scripts/coverage-linux.sh`). Both builds run even when the native library comes from the CI cache.
`NativeParseDemoTests` runs the built program on the native fixture dump and compares its output
with the managed whole-result parse of the same file, and covers the usage, missing-file and
empty-file exits; the tests fail, not skip, when the program was not built. The demo is neither
packed nor shipped.

### Producer selection

`FileIndexOptions` names a `Root` (`RootKey`) and a `Producer` (`ProducerSelection`: `Automatic`,
`MftOnly`, `WalkOnly`). The open reads the volume facts once, before cache lookup, and
`RootResolution` picks the producer: the MFT when `MftEligibility` finds the volume eligible,
otherwise a walk with the reason on `RootStatus.MftUnavailable` (`Automatic`) or a `Failed` root
(`MftOnly`); `WalkOnly` never touches the MFT source. The producer is fixed for the index lifetime
and each root selects its own, so an application can combine MFT-scanned roots with directory-walked
roots across its indexes. A directory root on an eligible volume is a view of the volume's block
rooted at its resolved row. When a known local volume is not ready, including an NTFS volume whose
full serial query fails, an `Automatic` or `WalkOnly` walk can still reach `Ready`. It opens and
rescans privately because the volume identity is unknown. `ExistingOnly` reports `CacheDeclined`
even if a zero-serial block exists.

An operational producer failure leaves the root `Failed` with `RootFailureKind.ProducerFailed`, for
MFT and walk alike. A failed rescan keeps the previous block and records `RootStatus.Failure`
with the scan attempt's kind (`ProducerFailed` or `MftUnavailable`); a successful replacement clears
it. Argument validation at admission (null options, null `Root` on a non-dump open, undefined
`CacheMode`, missing cache directory, dump-source option conflicts) throws before any root is
produced. A root that cannot start production, including an MFT-only volume needing a scan with a
null `MftSource`, settles `Failed` / `RootFailureKind.MftUnavailable`. Caller cancellation aborts
the operation, and a cancelled open releases its adopted block. An `Automatic` open whose cold scan
finds the MFT unavailable (`NoMftSource`, `BrokerUnavailable`, or `ElevationDeclined`) falls back to
a walk with that reason in `RootStatus.MftUnavailable`; an operational MFT scan failure
(`ProducerFailed`), a rescan failure, or any `MftOnly` failure never selects a walk.

Warm adoption compares the header's `ProducerKind` directly with the selected producer before
cache-tag, root and journal checks. A mismatch closes and best-effort deletes the rejected block
under the owner lock, then cold-scans; cache-only opens report `CacheDeclined`. A cache-only open
never scans, so it never deletes a rejected block: every rejection (format, serial, producer kind,
root, tag, shape) leaves the file in place for a writing open to rebuild. Walk roots have no
live watch, even when MFT roots use a watch-capable source. Their list is as old as
`RootBlockStatus.ScanTimestamp` until the consumer calls `FileIndex.RescanAsync`
([API decisions](api-decisions.md#live-watch-is-mft-only-in-030-walked-roots-refresh-when-asked)).

### Directory source

The walk reads a directory, the root's own attributes and the root's presence through the internal
`IDirectorySource`, never the file system directly. Production uses `FileSystemDirectorySource` (a
`FileSystemEnumerator`); `FileIndexOptions.DirectorySource` and
`WalkProducerOptions.DirectorySource` are internal, so only the test assemblies can replace
it, with an in-memory tree (`MFTLib.Tests.TestSupport.MemoryDirectoryTree`). The seam is one generic
call per directory: the source takes the reader's consumer as a struct type argument, so each entry
is a direct call and the hot path has no per-entry interface dispatch or allocation. Pruning by
name, pattern, attribute, reparse point and path, scheduling and buffering stay in
`WalkDirectoryReader` and the producer, so an in-memory tree exercises them for real. A walk
benchmark gate (`Benchmark.exe directory-walk`, medians over alternating runs, base against
branch) guards the seam against regression.

### Walk traversal

Concurrent directory readers copy every entry's name and metadata into owned buffers. One
calling-thread writer commits completed directories and reports progress, writing every parent
before scheduling its children. Root is row zero and parents itself; row order between directories
is unspecified. Every walk holds one base permit and borrows only immediately available extra
permits from the process-wide processor-sized `WalkLimit` budget, shared across indexes
and roots. A walk limited to one reader is sequential: the writer reads each directory itself.
Otherwise the writer only commits and dispatches: it lends the base permit to one reader at a time,
dispatches before every take, and never reads while it could dispatch. A reader returns its permit
as soon as its directory is read, so a slow writer never idles a permit.

Completed directories wait in a waiting channel with one slot per reader, and a walk has at most
twice its reader count of jobs outstanding, reading or completed. Memory is bounded by those
whole-directory payloads plus the directory frontier, not by a fixed byte ceiling. Known filesystem
failures retain the observed prefix, mark the directory skipped and prevent descent beneath it.
Readers check cancellation before each enumerator advancement; the writer checks before every row.
Cancellation, faults and exhaustion cancel publishers and join all workers before releasing the base
permit or disposing the block, while extra read permits intentionally return before publication as
each directory finishes reading. Parallel traversal ships unconditionally in 0.3.0.

### MFT source

`FileIndexOptions.MftSource` is one `MftIndexSource` carrying the block producer and the watch
source of every MFT-backed volume, so the two cannot come from different connections.
`BrokerSession.CreateIndexSource()` builds the broker-backed one.
`MftIndexSources.FromLocalVolumes(scanOptions)` builds the in-process one for a caller that is
already elevated: `LocalMftBlockProducer` plans capacity from the volume geometry, creates the
requested block and fills it through `MftBlockScan.WriteToBlock`, stamping the live journal cursor
armed before a cached scan, with no broker process or pipe. It has no watch source, so watch start
and catch-up report `NotApplicable`, and `RootWatchStatus.IsSupported` is false. Concurrent direct
live-volume and dump scans share the process's parse threads through `ParseThreadAllocator`.

Cache reopening adopts only when the journal identifier matches and its next USN exactly equals the
stamped cursor; recreation, trimming or movement causes a rescan, with `JournalAdvanced` reporting
movement without retention-size hints. An unavailable or incoherent journal observation adopts
without loss. Cache-only opens keep the snapshot flagged unresumable with its loss report.
`CacheMode.Disabled` scans skip the cursor query and stamp zero; cached scans fail as
`ProducerFailed` without an active journal. Dump blocks retain zero cursors and are never cached, so
they never reach a cache freshness check. The factory opens nothing until the first scan; a process
that cannot open the volume fails the volume as `ProducerFailed`. A process with no MFT source
leaves `FileIndexOptions.MftSource` null. When an MFT volume needs a scan, its failure kind is
`RootFailureKind.MftUnavailable` with reason `NoMftSource` and its library message is `Volume
{volume}: no MFT source is available to scan this volume.` The application maps the kind to its own
display text using its known context.

A rescan cannot recover the root while the source remains null. Usable cached blocks still open, and
a failed rescan retains an existing block. Walk roots ignore the source. Watch start reports
`NotApplicable`, carries no failure exception, and records no watch request. The block producer
delegate, the watch source and root watch interfaces and their records are internal; only MFTLib
implements them, and tests build sources through `MFTLibTestExtensions`. `JournalBrokerHost` and
`LocalMftBlockProducer` take the internal `IVolumeAccess` contract: cursor query, record-batch scan,
bounded journal read, watch, volume information and journal grow. Every operation is a nonnullable
method. `LiveVolumeAccess` is the production implementation and owns native resource lifetime. The
internal `ScriptedVolumeAccess` in MFTLibTestExtensions throws for unsupported operations. The local
producer receives its TimeProvider independently of volume access and samples completion time after
batch enumeration.

### Watch events

`FileIndex.WatchChanged` reports every change of the root's derived `RootWatchStatus.State` or
`RootWatchStatus.CatchUpFraction` and every fault as one `WatchChange`, whose `Watch` is the root's
`RootWatchStatus` with a `Version`, whose `Root` is the
receiving view's root and whose `Fault` is the fault, when there is one. The snapshot is built by the same helper `Status` uses, noted
inside the state-lock section that made the change or settled the fault, and delivered with neither
`StateLock` nor a write gate held, in version order. Handlers follow the `Changed` reentrancy
rules. The full contract is in `docs/watch-lifetime.md`. A consumer seeds its history from
`Status.Watch`, the same type an event carries; event faults live only on the event.
During catch-up, the fraction is the latest throttled sample of USN distance to the fixed replay target.
A terminal `1.0` sample follows the applied replay and precedes the marker that settles `WaitForCatchUpAsync`.
`WatchFault.IsRecovering` classifies recovery associated with a fault notification rather than
querying current watch health.

### Managed names

`MftResult.ReadBatches` copies each record's name out of the native string pool while it builds the
batch, so an `MftRecord` stays valid after the native result is freed.

### Streaming block production

Every block producer, local, dump and broker alike, writes its rows while the volume or dump is
still being parsed. `IVolumeAccess.OpenVolumeScan` (a live volume, through
`MftVolume.OpenSliceStream`) and `MftDumpInput.OpenSliceStream` return an `IMftSliceSource`:
`MftSliceStream` runs the streaming export on a thread of its own, copies each slice the sink
receives into pooled arrays (`MftParsedSlice`) and hands it to the writer through a bounded queue of
64 slices, so a slow writer holds the parser back instead of growing memory. `MftBlockRowWriter` is
the one row writer: it writes each packed entry (`MftPackedEntry`) straight into the block without
materializing an `MftRecord`, applies `FreedRowTrust` when the scan includes freed records, checks a
dump's records through `MftDumpRecordValidation`, and then applies the extension data sizes.

A callback failure is kept, stops the parse, and is what `IMftSliceSource.Finish` throws; a writer
that stops early (its name regions ran out, a dump check failed, the token fired) disposes the
source, which stops the parse at its next slice and waits for it. Materialized records reach the
writer only through `MftRecordSliceSource`, which packs each batch into one slice (test scripts and
benchmarks).

### Record readers

`MftVolume.ReadRecordBatches` (a volume) and `MftDumpInput.Parse` (a saved image) are internal
whole-result parse paths used by scan wrappers, tests and benchmarks, for callers that want records
rather than a block; `MftIndexSources.FromMftDumpFile` is the only public dump route. Both support
the same progress, `ParseThreadAllowance` and cancellation controls (supplied directly on
`ReadRecordBatches` or grouped into `MftFileScanOptions` for `MftDumpInput.Parse`) and share one
managed path (`ParseToResult`) over one native core (`ParseMftImpl`); the dump export and the volume
export both take the control block and callback. `NativeParseControlScope` owns the native control
block for parses and native record reads. It drains cancellation callbacks and detaches any parse
thread allowance before freeing the block.

Neither parse filters names or resolves paths. `ReadRecordBatches` also returns freed base records
when its `MftScanOptions.IncludeFreed` is set; a dump parse never does. The scan's `MftScanOptions`
value travels unchanged from the producer to the native parse and the block writer; the count of
records the parser passed over reaches the caller through the `recordsOmitted` callback.
`MftResult.TotalRecords` is the examined count. `MftResult.ReadBatches` yields bounded batches of
materialized records, so no batch borrows the native result that `ReadRecordBatches` frees when its
enumeration ends or is disposed.

### Volume handle and journal ownership

`MftVolume` owns one synchronous volume handle and MFT record parsing. Its internal `Journal`
component, `UsnJournalVolume`, borrows the same handle for cursor, settings, bounded reads, and
growth. The owner closes that handle; retained journal components reject operations once it is
closed. Watches create a separate overlapped handle through `UsnWatchSession`, whose pending read
and cancellation registration finish before its event and handle are released.

### Malformed journal records

A `FSCTL_READ_USN_JOURNAL` output buffer is the next USN followed by zero or more whole records
([walking a buffer](https://learn.microsoft.com/en-us/windows/win32/fileio/walking-a-buffer-of-change-journal-records)),
each aligned on a 64-bit boundary with `RecordLength` as the step to the next one
([USN_RECORD_V2](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-usn_record_v2)).
The native reader validates a whole buffer before it takes any record from it. A record shorter
than its header or longer than the bytes left is malformed; zero bytes after the last record are
not. A malformed buffer is an error: a watch read returns no entries and keeps its starting cursor,
and a multi-buffer read stops with its cursor before that buffer, so no cursor past the unread
records is published or saved. The read request asks for major version 2 only.

Malformed framing does not establish whether the journal still retains the checkpoint. An independent
journal observation can prove [checkpoint loss](checkpoint-loss.md). When no loss is proven, a live
watch (including backlog replay) receives a broker error frame and the root raises a `Volume` fault,
whose recovery rescans and arms a fresh cursor at the journal's tip. A catch-up after a scan is an
ordinary failed scan: an open or `RescanAsync` fails, a recovery re-attempts it once, and a second
failure raises a `Recovery` fault.

### ElevationUtilities

Names the public route to elevation: `DefaultProvider`, the production `IElevationProvider`. Callers
supply a timeout appropriate to their operation; the shared Defender exclusion sequence allows 60
seconds for its elevated child. `IsElevated()`, `CanSelfElevate()` and
`TryRunElevated(IReadOnlyList<string> arguments, TimeSpan
timeout)` are interface members; `TryRunElevated` relaunches the executable with the `runas` verb and quotes each argument through `ProcessStartInfo.ArgumentList`, which .NET honours with `UseShellExecute
= true`. `TryAddDefenderProcessExclusions` is the one Windows Defender process-exclusion sequence
built on those members ([Defender exclusions](elevation.md#windows-defender-process-exclusions)).
The internal `DefaultElevationProvider` holds the logic and takes its process, platform and wait
dependencies through an internal constructor, so tests build their own instance with fakes.

## SampleProgram.Direct and SampleProgram.Watch (C# Console Apps)

The two samples, each a CLI that compiles against the public API with no access to MFTLib internals;
together their IL is the caller set the public surface is measured against. The heads-up dialog,
unattended check, console primitives, common status reporting and common option readers live in
`SampleProgram.Shared` and compile into both samples as linked source. Each sample owns its
elevation flow; Direct owns self-relaunch/output redirection and integer/date option readers, while
Watch owns per-root index opening and `FileIndexSet` coordination. Each verb is small, so a public
member that needs contortion to appear is an internalization candidate, not a reason to grow a
sample.

### Direct

Direct opens a `CacheMode.Disabled` `FileIndex` in this process, with no broker and no watch.
`--source local` (the default) is `MftIndexSources.FromLocalVolumes` and self-elevates;
`--source dump --dump-file PATH` is `MftIndexSources.FromMftDumpFile`, needs no elevation and runs
on every platform. Verbs: `search` (name, exact, case, under, directories or files, size and date
bounds, `--stream`, `--limit`, `--include-freed`), `tree`, `children`, `open`, `content` (reads one
file's resident data through `FileIndex.ReadInlineContentAsync` and prints the outcome, the byte
count and, on the console only, a bounded hex and text preview: an elevated run's `output.log` gets
the outcome and byte count alone; it works with `--source dump` unattended), `largest`,
`duplicate-names` and `scan`, plus `exclude-defender` (no volume; it calls
`ElevationUtilities.TryAddDefenderProcessExclusions` for the sample's own executable).

`--include-freed` sets `MftScanOptions.IncludeFreed` and `SearchQuery.IncludeDeleted` together,
prints `FileEntry.IsDeleted` per row, and is refused on a dump, which never yields freed rows. The
`open` verb prints a known last-write timestamp in UTC, or `<unknown>` when
`FileEntry.IsLastWriteTimeKnown` is false, before attempting to open the entry, then the file's
length and, on the console only, its first bytes.

### Watch

Watch opens one `FileIndex` per root over `BrokerSession.CreateIndexSource()` and coordinates
multi-root queries through `FileIndexSet`, the path consumers ship, and also dispatches `--broker`
through `ElevatedEntryPoint`. Verbs: `watch` (the default; state changes, faults and each
`FileChangeKind`, plus a machine-wide inventory and a root-directory check through the
`FileIndexSet` queries `Enumerate`, `Find`, `Search` and `EnumerateRows`), `scan` (one pass: a
`CacheMode.Disabled` open per root that prints each root's `RootStatus` rows, skipped records and
checkpoint loss), `rescan` (rescans each root's `FileIndex` and reports each result), `journal`
(settings, `UsnJournalSettings.QueryMaximumRecommendedSize` via `--maximum-recommended`, or
`BrokerSession.GrowUsnJournalAsync` with a target settings struct and optional
`--allow-above-maximum`), `cache` (`CacheDirectory.InspectCached`, and `--clear` through
`DeleteCached`) and `elevation-status`.

The other verbs open cached indexes, so they show `RootBlockStatus.Origin`, `CacheLocation` and
checkpoint loss, including its growth-target refusal reason. Every scan stores every name, and the
sample tag is `SMPW` version 3. Every verb that opens indexes opens one `FileIndex` per named root
concurrently and builds a `FileIndexSet` over them; only the `watch` verb calls the set queries, and
the other verbs act on each index in turn. One session launches its broker on the first needed scan,
so one UAC prompt serves the run, and `--connect-timeout N` sets the seconds it waits for the broker
(`BrokerSession(launchBroker, connectTimeout)`).

`scan`, `watch` and `rescan` take `--prune-name NAME`, repeatable, as
`DirectoryWalkOptions.PrunedDirectoryNames`. Only walked roots prune, so `--producer mft` refuses it.

`--producer walk` is accepted by `scan` and `rescan` only, and needs no elevation. A walked root has no
live watch and no USN journal, so `watch` and `journal` refuse the combination at parsing (exit code 2).

An attended watch accepts `add-root <path>` until Enter or end of input. Added views reuse the
source, join the change counter and final stop, and participate in the final FileIndexSet queries
and disposal. The `cache` verb lists with exit code 0. With `--clear`, it attempts every selected
block in the cache directory, prints each deletion outcome once, and returns 1 if any outcome is
`InUse` or `Failed`, otherwise 0 (including when no blocks match).

### Direct row algorithms

`largest` and `duplicate-names` are implemented in the sample over `EnumerateRows`. `LargestFiles`
keeps a bounded heap of live, known-size files and prints paths and sizes followed by an entry
count. `DuplicateNameSieve` and `SieveBitmap` make several hash passes, then group real names
without regard to case. The query selects live files; the sample excludes empty names. Members keep
enumeration order; the verb prints each name, member count and first member's path. Only the bitmaps
are bounded (about 80 MiB at maximum bucket count); final candidate and duplicate-group storage
depends on surviving rows. Each pass takes its own snapshot and may see concurrent changes.

The `scan` verb adds a per-root inventory in one `EnumerateRows` pass with `IncludeDeleted: true`:
live files, live directories (including the root), and retained deleted rows. Deleted files and
directories count only as deleted; free slots are excluded. `IsDeleted` separates retained history,
and `IsDirectory` classifies the live inventory. A second per-root line reads `IsSizeKnown`,
`IsLastWriteTimeKnown`, `Attributes` and `LastWriteTime` from the same rows to report unknown-size,
unknown-last-write, hidden and newest-known-last-write figures for the live files.

### Elevation

A verb that launches the broker stays unelevated and the broker asks for elevation; a Direct local
scan self-elevates through `ElevationUtilities.DefaultProvider`, waiting indefinitely for the
elevated child process. Just before either prompt an attended run shows a blocking, system-modal
`MessageBoxW` heads-up (with a beep) naming the executable and the exact arguments, so the UAC
prompt that follows is expected: OK continues, Cancel prints the manual-elevation fallback and exits
1, a dismissal within 0.75 seconds is treated as an accidental key press and the dialog is shown
again, and a dialog nobody answers within five minutes counts as Cancel. With
`MFTLIB_SAMPLE_UNATTENDED=1` the samples show no dialog and request no elevation at all (see
[Elevation: attended and unattended runs](elevation.md)).

The dialog lives in the samples, never in `ElevationUtilities`, so a consumer's runtime flow gains
none; it is skipped when already elevated and in an unattended run, and a Direct run that cannot
self-elevate (including a session with no interactive desktop) shows none and prints the
manual-elevation fallback; a Watch broker launch does not consult self-elevation and shows it in
every attended unelevated run that can reach the broker (a `--producer walk` scan or rescan cannot). Verbs call the library through `internal Func` seams on `SampleHost`
that `MFTLib.Tests` replaces.

## Benchmark (C# Console App)

Measures warm packed-index queries, the directory walk and MFT enumeration, and the index write and
growth paths. Commands, report contract, comparison rules and the committed release report are in
[benchmark](benchmark.md).

## VolumeAccuracy (C# Console App, developer tool)

`VolumeAccuracy.exe DRIVE [--examples N] [--report PATH] [--compare-last-write]` compares what
MFTLib reads from a real NTFS volume with an independent directory walk and exits 3 on an
unexplained difference ([volume accuracy check](volume-accuracy.md)). It is not packed and not a
sample: it opens a `CacheMode.Disabled`, `MftOnly` `FileIndex`, self-elevates like Direct
(`MftIndexSources.FromLocalVolumes`, local volumes only) and compiles `SampleProgram.Shared` as
linked source for the heads-up dialog, unattended switch and output-log plumbing.

## MFTLib.Tests (C# MSTest)

Unit, integration and contract tests for the library, the broker, the samples, the benchmark, the
public surface and the agent instructions.

## MFTLibTestExtensions (C# Library)

Public, consumer-facing `BrokerTestHarness` that runs a real broker host in process over in-memory
control and volume pipes and returns an `InProcessBrokerHandle` connected to it, with `Crash()` to
simulate broker death and `Scans` to read the scans it served. A test scripts the host through
`ScriptedBrokerVolumes` (journal cursor, scan, catch-up, watch and journal grow sources) and
`ScriptedScan`; the harness supplies fixed volume sizing (256 KiB of 1024-byte records). The
volume-query override, client clock, per-pipe connection failures and held host writes stay internal
seams for `MFTLib.Tests`. `BrokerTestHarness` maps `ScriptedBrokerVolumes` into
`ScriptedVolumeAccess`. Missing scan, watch and grow scripts throw their named refusal from the
fake. Missing read scripts return no new journal entries, and missing volume-query scripts return
the fixed small volume.

Every in-process handle receives its scan log and section resources at construction. Every scan
attempt reaching the host's scan-start observation is recorded before its cursor query, including
attempts later refused by a missing scan source. A host that fails before starting a scan has an
empty log. Disposing the handle drains the process and then releases its writer and sections. Host
faults surface only through production behavior: the `InProcessBrokerHandle.Ended` task, an
`IOException` on pending operations, and `Error` frames; disposing the process never throws a host
fault.

`SyntheticBlock`, `SyntheticBlockEditor` and `SyntheticMftProducer` seed, edit and read cache blocks
and produce MFT blocks through the production block writer, so consumer tests never call the block
writer. `SyntheticCacheSlot` holds a slot's production owner lock without touching the block, so a
consumer test observes busy-versus-invalid slots through `CacheDirectory.InspectCached` and the
cache commands without spelling the lock file name; disposing releases the slot and never unlinks
the lock, and `LockPathFor` names the sibling lock for asserting that a command left it.
`MemoryCacheDirectory` keeps a test's cache in memory: `Apply` points an open at it, the
`SyntheticBlock.WriteCached` and `Edit` and `SyntheticCacheSlot.Acquire` overloads that take it seed
and hold its slots, and its `InspectCached` and `DeleteCached` are the cache commands over it.
`SyntheticVolumeFacts.ApplyPresence`, or `isRootPresent` on `SyntheticVolumeFactsResult`, states
whether a root is present, so a root with no host directory opens. Ships as the separate
`MFTLib.TestExtensions` NuGet package at publish time; never folded into the `MFTLib` package.

`ScriptedWatchSource` and `ScriptedVolumeWatch` script the live watch an index runs beside its scan,
without naming the internal `IIndexWatchSource` or `IIndexVolumeWatch` (an internal adapter presents
them to the index), `SyntheticIndexSource.Create` joins a producer and a watch source into the
`MftIndexSource` an index takes, and `SyntheticJournalRecord` and `SyntheticScanRecord` supply
journal and scan records. `ScriptedWatchSource.Starts` lists each watch start as a
`ScriptedWatchStart` (volume and resume cursor), `SyntheticCheckpointLoss` sets the raw journal
positions of a `JournalCheckpointLoss`, and `DefenderExclusionIsolation.ScriptPowerShell` returns a
`ScriptedPowerShell` that records PowerShell launches. Test-package shapes: a double's configuration
properties are init-only, except one a test changes while the double runs
(`ScriptedWatchSource.StartFailure`, documented `set`); batches of `SyntheticJournalRecord` are
`IReadOnlyList` in every public signature; and no public type lists a non-public base type or
interface (`TestPackageSurfaceTests`, with a negative control).

## Native error messages

C++ exceptions do not cross the native C ABI: exports translate them into their existing
error-message, null-pointer or boolean failure channels, and exception failures return no entries.
Worker exceptions are carried to the joining thread, all started workers are joined on failure, and
out-of-memory handling does not allocate.

Native exports write failure reasons into fixed-size `MftMessageChar errorMessage[256]` buffers on
their result structs (`MftParseResult`, `MftDumpInputInfo`, `MftInlineReaderInfo`,
`MftInlineReadResult`, `UsnJournalResult`). Each unit is UTF-16: `wchar_t` on Windows and `char16_t`
elsewhere. Use the `SetErrorMessage` helper in `MFTLibNative/internal.h` - a variadic template that
deduces buffer size, truncates via `_snwprintf_s(..., _TRUNCATE, ...)` on Windows or `std::swprintf`
with explicit NUL termination on POSIX, uses fixed stack storage to narrow the ASCII message into
UTF-16 units on POSIX, and asserts in debug builds if a message doesn't fit. Avoid calling
`swprintf_s` / `snprintf_s` directly at error-write sites; the helper keeps `cert-err33-c` silent
and centralizes the truncation semantic.

## Native test hooks ship in the release DLL

`MFTLibNative/core/test_hooks.cpp` exports failure-injection and observation hooks
(`SetAllocFailCountdown`, `SetReadFailCountdown`, `SetUsnIoFailError`, `SetUsnWatchPipe`,
`GetChunkThreadCounts`, `ResetTestState` and the rest). `GetInlineSegmentProbes` reports how many
`$MFT` runs inline content run lookups examined while `SetInlineSegmentProbeCounting` armed
counting, since the last `ResetTestState` (which disarms it), so a test bounds the lookup by
operation count without a production lookup paying for a shared counter. A `DumpSetup` fault still
armed when the dump part reopen loop starts fails the parse with a distinct message, so a test tells
reserve-first from reopen-first. `SetVolumeMemorySource` serves every volume read of one handle (the
tests pass a null-device handle) from a caller-pinned image until a null handle or `ResetTestState`
disarms it. `SetMountedValidDataLengthSource` stands in for the `$MFT` valid data length a mounted volume
reports: it calls the test back once per layout read, so the test can also change its image between two.
`SetFileRecordControlSource` answers the control codes a mounted record reader issues, in place of the volume. On
POSIX, `SetInterruptedIo` and `GetInterruptedIoCalls` cover positioned I/O retries and short-read
accumulation by injecting results or limiting the first real read (`NativeInterruptedIoTests`).

They are compiled into the Release `MFTLibNative.dll` that the NuGet package ships, deliberately.
The exports are test-only and unsupported: they are not part of the managed public API, and they may
change or disappear in any release. Their managed `DllImport` declarations live in `MFTLib.Tests`
(`TestSupport/NativeTestHooks.cs`), which also declares `GenerateFixtureMftUtf8`.
`MFTLib.Tests.TestSupport.MftFixture.Generate` calls that fixture export with a null-terminated
UTF-8 path. The only native test-support export MFTLib itself declares is
`GenerateSyntheticMftSizedUtf8`, reached from `MftVolume.GenerateSyntheticMFT`, also taking a UTF-8
path on every platform. `Benchmark.exe native-timings --synthetic N` uses that bulk generator
through the same method (Benchmark has `InternalsVisibleTo`), so Benchmark keeps no managed copy of
it.

Why they stay:

- The shipped DLL must be the tested DLL. Coverage and CI exercise the exact binary in the
  package, failure paths included. Compiling the hooks out for the package would mean tests run
  against a different binary than consumers get, and would add a second native build
  configuration to the vcxproj, CMake, the coverage scripts and CI.
- The checks cannot live anywhere else. They sit in front of allocations and reads inside the
  parser and journal code, so a managed package such as `MFTLibTestExtensions` cannot provide
  them. `MFTLibTestExtensions` does not use them.
- They are not a privilege boundary. Only code already loaded in the same process can call the
  exports, and such code can already do worse.
- The measured throughput difference is within run-to-run noise (about 2 percent
  against a 10 to 25 percent spread); the hook-free DLL saves only 2,048 bytes.
  I/O and memory throughput dominate the benchmark, not parser overhead.

Revisit this only with a measurement that shows a cost: a quiet-machine benchmark where the
hook-free build wins by more than the run-to-run spread. Do not propose removing the hooks
from the shipping DLL on the grounds that test code is present in a release binary.

## Public surface

A type or member is public only when a consumer needs it in production code. Test-only
access goes through `MFTLibTestExtensions`, which forwards to internal code and never
re-implements it, and `InternalsVisibleTo` on the MFTLib assembly names only `MFTLib.Tests`,
`MFTLibTestExtensions` and `Benchmark`, never a consumer assembly.

`MFTLib.Tests/PublicSurfaceTests.cs` pins the surface with a reflection enumerator,
`MFTLib.Tests/PublicSurfaceEnumerator.cs`. It walks every public top-level type, whatever its
namespace, and every public or protected nested type at any depth, and lists every public or
protected constructor, method, property, field and event each type declares. Members the
compiler synthesizes are included because consumers can call them: record equality members and
operators, `Deconstruct`, the clone method, and on unsealed records the copy constructor,
`EqualityContract` and `PrintMembers`.

Each approved line names the declaring type, then the member kind, modifiers, name, parameters and
type, for example `MFTLib.Index.FileIndex :: method public DisposeAsync() :
System.Threading.Tasks.ValueTask`. Types are written with every nesting level's own generic
arguments (`Outer<T>.Nested<U>`, never `Outer<T, U>`) and with the nullable annotations the
compiler's `NullableAttribute` and `NullableContextAttribute` metadata carries, including on
unconstrained generic parameters, plus the nullable flow attributes such as `MaybeNullWhen`. The
enumerator decodes that metadata itself because `NullabilityInfoContext` reports an unconstrained
`T` and `T?` alike. Lines are sorted ordinally.

The approved files in `MFTLib.Tests/PublicSurface/` are `MFTLib.approved.txt` (every MFTLib type
outside `MFTLib.Index`), `MFTLib.Index.approved.txt` and `MFTLibTestExtensions.approved.txt`. The
test fails on any added or removed line and prints both sets. A change to the public surface is
therefore a diff to an approved file in the same pull request. A pull request that grows an approved
file names, in its body, the consumer production caller of every added member. The negative control
in `PublicSurfaceTests` runs the enumerator over fixtures and pins each of these properties.

Detection contract: the gate pins the set of public and protected types and members of the MFTLib and MFTLibTestExtensions assemblies (the namespaces MFTLib,
MFTLib.Index and MFTLibTestExtensions), each with its signature: the declaring type with every
nesting level's own generic arguments, the name, the parameter and return types, and the
nullable annotations the compiler records on them. Adding or removing a type or member, or
changing a signature, fails the test. Modifier and annotation rendering covers the constructs
these assemblies use today. A construct the formatter does not render still appears as a line
when it is introduced, so its arrival is reviewable, and rendering for it is added when MFTLib
first uses it. Not rendered today: type-parameter variance, function pointers, volatile fields,
scoped parameters, control characters in literals, and nullability on base types, interface
implementations, generic constraints and accessor flow attributes. That is a stated limit of the
method, not a defect.

### Caller gate

Every authored public or protected member and type of `MFTLib` and `MFTLib.Index` needs a real
caller, and `MFTLib.Tests/PublicMemberCallerTests.cs` proves it. The caller is a use in
`SampleProgram.Direct` or `SampleProgram.Watch`, or, for the narrow exceptions below, a consumer
production caller. `MFTLib.Tests/MetadataSurfaceReader.cs` and `MetadataSurfaceReader.IL.cs` read
the compiled assemblies with `System.Reflection.Metadata`, never loading them. One side is the
library's surface; the other is the set of member, generic-method and type references in the IL of
the two samples. Both sides key a member by declaring type, name and a signature decoded by one
provider, so overloads stay apart. An enum is referenced by its type, and its literals ride with it.
A property or event is referenced when any accessor is.

A member is excluded as synthesized only on evidence in the compiled metadata: a member carrying
`System.Runtime.CompilerServices.CompilerGeneratedAttribute` (matched by full name; an unrelated
attribute of the same short name hides nothing) is not surface (record equality, the clone method,
`PrintMembers`, the synthesized `Deconstruct` and copy constructor, and compiler-generated members
generally), nor is a record's `EqualityContract` whose property itself carries the mark. The primary
constructor carries no mark, so it is excluded when its parameter names and types equal the marked
`Deconstruct` exactly; a zero-parameter positional record, a record whose author wrote the
primary-signature `Deconstruct`, and a primary constructor with an `in` parameter leave no such
evidence and keep the constructor on the surface, which fails loudly. Everything else a record
declares is surface, every property included.

A type is a record when it carries the `op_Equality` the compiler marks; an authored `PrintMembers`
or `op_Equality` on a class does not make it one. Metadata cannot tell a compiler mark from the same
attribute applied by hand to an authored member or operator, so that case is outside what the gate
detects.

A record's automatic property (every exposed accessor marked) is called either by a sample reference
to one of its accessors or by a sample reference to a public constructor of the record whose own IL
stores one of its arguments (`ldarg` 1 or higher, immediately followed by `stfld`) into the field
the property's getter reads, which is how a positional property and an authored
`{ get; init; } = First;` are initialized. The credit follows the field store, never names. The
constructor must be straight-line: no branch of any kind, no `starg`, and exactly one `stfld` of
that field, so an overwritten, mutated or conditional store, and a constructor with a guard branch,
credit nothing and the property then needs an accessor reference. A store through a setter, of a
constant or computed value, into another field, from an `in` parameter, or in a constructor that is
not public also credits nothing. A constructor that delegates with `this(...)` and also stores an
argument itself is credited on the same terms; pure delegation credits nothing. Constructor credit
is evidence of a direct store, not a proof of data flow.

A `constrained. T` prefix followed by `callvirt` of `ToString`, `Equals(object)` or `GetHashCode`
declared on `System.Object` dispatches to the override `T` declares, so it counts as a reference to
a method of `T` that is virtual and reuses a slot that starts at `System.Object`, never a method
that hides it with `new`, and never an override of such a hiding method in a descendant (an ancestor
that introduces the same method on a new slot, a base class from another assembly other than
`ValueType` and `Enum`, and a generic base are refused): `T` is a library type or a closed
instantiation of a library generic type (credited to its definition). A type-parameter constraint,
an interface callee, a prefix separated from its call by another instruction, a boxed or
`Nullable<T>` receiver and string interpolation credit nothing, and `Equals(T)` is a different
member.

The gate reads the library project's own build output, because coverage instrumentation rewrites the
copy beside the tests, and fails on every platform when that output is missing. It also fails when
two public members share a key, because a function pointer parameter renders as `fnptr`. A public
type outside those two namespaces fails the gate by name, so a new namespace cannot escape it. The
failure message lists each unreferenced member by type, name, parameters and result.

A new public member is admitted by a real sample use. Its implementation belongs in the sample that
uses it, and in `SampleProgram.Shared` only when both samples use it. A member with no sample use
and no consumer production caller is internalized. Two lists in the test are the only exceptions,
one entry per member, each with a reason. The exempt list holds members with no sample use that a
consumer production caller needs; each reason names the consumer repository and file, never a line
number (which rots), and each key is the member's full display text, with generic arity, parameters
and result, so an entry cannot cover a sibling overload.

The one exception is a `ToString` reached only by string interpolation, which emits no member
reference and so is invisible to every check; its entry also cites the line that formats the value.
An exempt reason is a statement by a person; no check verifies it against consumer IL. The constant
list covers the `const` fields the compiler inlines, which leave no IL reference; a second test
requires it to equal the literal fields the library metadata declares, in both directions. An entry
that names no member, or whose member gained a sample use, fails the gate.

The full gate runs on every platform, and a missing `SampleProgram.Watch.dll`
fails the test. Controls assert
member identity, never counts: the real sample references with one known member removed must
report exactly that member; `MFTLib.Tests/CallerGateFixtureCaller.cs`, whose compiled but uninvoked method
references the launcher-and-timeout `BrokerSession` constructor, must be found by
the type-scoped collector with the parameterless constructor absent;
fixture types prove that records keep their authored `Deconstruct`, `ToString`, constructor overloads and
copy constructor while the synthesized members are dropped, that the evidence-free shapes behave as described
above, and that overloads differing only by arity or indexer parameter get distinct keys, that the namespace check fires, and that duplicate keys are
reported. `CallerGateReaderTests`
proves the credit rules through real IL: a generated assembly calls the fixture members, and each constructor
store, accessor read and constrained call is credited or refused as described, one case per predicate.

### Updating approved files

To update an approved file, set `MFTLIB_PUBLIC_SURFACE_REGENERATE_TO` to a scratch directory
and run `PublicSurfaceTests`: the tests write the current surface there and fail on purpose.
Review the diff and copy the files into `MFTLib.Tests/PublicSurface/` by hand. A normal run
never writes an approved file.

## Source layout

`MFTLib/Sources` owns MFT block capacity planning, validation against the independently armed
cursor, parse admission, operation reporting and progress projection. Local-volume and dump
producers share `MftBlockProducerPipeline` for admission and block lifetime; dump preparation keeps
one input open and creates its block before the parse streams into it, so a block that exists when
the parse fails is that failed scan's scratch space. `BlockWriteProgress` is transport-neutral (a
`Scanning` sample of records processed out of the native slot count, then, once the rows are written
and no re-run with a larger name region follows, one `Indexing` sample; it signals posting
construction, not that the block is adopted) and projects synchronously to `IndexScanProgress`
through one saturating row-count conversion. The broker carries the same value on its wire. The
source-to-broker dependency guard uses explicit folder-owned type groups against compiled IL because
these folders share the flat `MFTLib` namespace.

The managed source is organized by responsibility:

- `MFTLib/Index` - the substrate-neutral packed index: block format, `FileIndex`, snapshots, queries, mutation, and the walk producer. It depends on the shared native boundary in `MFTLib/NativeInterop` and on four journal value types (`UsnJournalCursor`, `UsnJournalEntry`, `UsnJournalSettings`, `UsnReason`), a boundary `NamespaceBoundaryTests` enforces.
- `MFTLib/Mft` - scans, records, results and timings
- `MFTLib/Journal` - journal values and journal-volume read, watch, and growth operations
- `MFTLib/Sources` - direct producers, shared producer pipeline, capacity, validation, parse admission, row writing and neutral progress/operation contracts.
- `MFTLib/Broker` - elevated host and client, protocol adapters, shared section transport, liveness limits and diagnostics.
- `MFTLib/Elevation` - elevation detection and the injectable provider
- `MFTLib/NativeInterop` - native imports, ABI layouts, and handle/query helpers shared by the MFT and index code; `Kernel32` owns the create-file, device-control, and file-information seams
