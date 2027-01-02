# Packed index block format

One block file per MFT volume (shared by any directory views on that volume), or per walked root, holds the inventory selected by the consumer's scan.
It is the live index, the on-disk cache, and the producer's write target at the
same time. The format is documented for anyone reading a cache file; the types
that read and write it (`BlockFile`, `BlockWriter`, `BlockHeader`, `BlockLayout`,
`FileRow`, `LinkEntry`, `RowColumns`, `RowFlags`, `NamePool`) are internal to MFTLib, and tests
write blocks through `MFTLibTestExtensions`. A block is rebuildable from the filesystem, so there is no migration
code: incompatible format, identity, serial, or completeness means reject the
cache and rescan on a normal open. The stored producer kind must also match
the selected producer: warm adoption rejects a mismatch before cache-tag,
scan-shape, root and journal checks, closes the mapping and best-effort deletes the file under
the owner lock. A normal open scans with the requested producer; a cache-only open
reports `RootState.Failed` with `RootFailureKind.CacheDeclined`. A cache-only open never
scans, so it never deletes a rejected block either: every rejection on a cache-only open
leaves the file in place for a writing open to rebuild.

## Scan diagnostics

`RootBlockStatus.AccessDeniedSubtreeCount` counts subtrees the walk producer could
not enter during the scan that built the block, including directories that vanished before entry.
The header stores it, so a warm start reports the count of the scan that built the block.
`RootBlockStatus.SkippedRecordCount` counts records the MFT producer could not place,
including unsupported record identifiers, empty names, exhausted block capacity and allocated records
the native parser could not decode (another signature than `FILE`, an invalid fixup or a malformed
attribute).
All MFT producers saturate this diagnostic at `uint.MaxValue` when the scan's count is larger.
Records excluded by `MftScanOptions.IncludeFreed` contribute to neither count,
and neither does a directory `FileIndexOptions.DirectoryWalk` records without entering. These diagnostics describe the
current block's production: successful rescans replace the counts, and failed or cancelled
rescans retain them with the block. A warm start reports zero skipped records, because that
count is not stored in the block header. `RootBlockStatus.IsCapacityExhausted` reads the header's
capacity-exhausted flag independently of either count.

## File name

Two shapes, both ending in the full 64-bit serial of the volume that contains the root as sixteen
uppercase hexadecimal digits and the extension `.mlix`:

- A volume root, and every MFT block whatever the root of the view that owns it: `<drive letter>-<serial>.mlix`,
  for example `C-5E821C9B0BADF00D.mlix`. An MFT block is the volume's, so a directory view of it shares that name.
- A walked directory root: `D<sixteen lowercase hexadecimal digits>-<serial>.mlix`, for example
  `D0123456789abcdef-5E821C9B0BADF00D.mlix`. The digits are the first eight bytes of the SHA-256
  of the root key text (the normalized directory path) encoded as UTF-8. On a
  case-insensitive platform (Windows) the text is first mapped with the invariant simple uppercase
  mapping, the one `OrdinalIgnoreCase` equality of root keys uses, so every pair of equal keys
  (including sigma and final sigma) shares one name; on a case-sensitive platform it is hashed as written.

The serial is part of the name so a re-lettered volume never matches the wrong block, and all 64 bits are, so two
volumes whose serials differ only in the upper half (an `ntfsclone --new-half-serial` clone and its source) never share
a name. A name with any other serial width is non-canonical. A hashed
name cannot be turned back into a path, so every block stores its root key text in page 0
(see [Root key text](#root-key-text)); the name is derived from that text and the header's
volume serial, and a block whose file name differs from the derived name is invalid.
The `.mlix.lock` sibling, the `.retired-*` siblings and the private and cache-disabled
temporary names all derive from the same name.

The library owns both directions of this name: it writes the name and lists a
directory back into roots and serials (consumers list a directory with
`CacheDirectory.InspectCached`), reading the stored key of a directory-shaped file, so a consumer never parses
the name itself and a future format change is one edit rather than one edit per consumer.
`InspectCached` and `DeleteCached` compute the expected name stem of each selected root forward, keep that root as
the candidate's identity and open no file outside the selection. Slot ownership comes first: each candidate's owner lock
is tried before any block byte is read or validated, and a held lock reports `InUse` under the selected root whatever the
key storage holds. Once the lock is held, the stored key of a directory-shaped file names the result. Only an unselected
directory-shaped file has no identity until its key page is read; when its lock is held by another owner that page is read
to say which root is in use, and a file whose key cannot be read (or whose name is not the one the key derives) has no
identity to report and is reported through `rejectedFile` as "Unreadable block root key.", never deleted.

`InspectCached` accepts an optional `Action<CachedBlockRejection>? rejectedFile` parameter, which receives the full `Path` and a human-readable `Message` of each rejected file. The canonical lists returned by these APIs do not include rejected files. Rejection has two phases with different guarantees.

- **Malformed file name** (`Invalid block filename.`): reported while the top-level `*.mlix` enumeration runs, before root filtering and before any lock attempt, including when the selected root set is empty, because a rejected name has no validated volume identity. The file is never opened, validated, locked, renamed or deleted, and an exception thrown from this report propagates before any canonical inspection or deletion begins. A lowercase drive letter, an uppercase hash digit or a lowercase hexadecimal serial is non-canonical even on a case-insensitive filesystem.
- **Unreadable hashed key** (`Unreadable block root key.`): an unfiltered call (`roots` null) identifies a hashed directory-shaped name after its owner lock was attempted, by reading its stored key. When the key cannot be read, or does not derive the file name, the file is left in place and reported. That late report can follow candidates already inspected or deleted, may follow the creation of the file's `.lock` sibling, and an exception thrown from it propagates at that point. An explicit root selection skips a hashed name that matches no selected root before its lock or key is touched, so it never produces this report. For a selected root whose stored key cannot be read under a held lock, the selected root names the file: inspection reports it `Invalid` and deletion proceeds under the lock.

Lock siblings, retired siblings, and subdirectories are not inventory candidates. The callback is synchronous, its ordering is unspecified, and it should return promptly without modifying the enumerated directory. Missing or empty directories produce no notifications. A call that omits `rejectedFile` silently excludes rejected names.

```csharp
var rejected = new List<CachedBlockRejection>();
var statuses = CacheDirectory.InspectCached(cacheDirectoryPath, null, rejected.Add);
foreach (var entry in rejected)
{
    Console.WriteLine($"{entry.Path}: {entry.Message}");
}
```

Each `CachedBlockStatus` carries a `CachedBlockFile` (root key, volume serial, full path, size and
last-write time) and an `Availability` of `Available`, `InUse` or `Invalid`. `Validation` is
null unless the block is invalid, and then gives the rejection reason.

## Cache ownership

A live index owns its canonical block through a sibling `<volume>-<serial>.mlix.lock` file held
open with `FileShare.None` for the block's whole lifetime (an exclusive flock on Unix). A
second `FileIndex` that cannot take the lock never validates, renames, or deletes the block:
validating a block another index is mutating can observe a half-updated header or name
descriptor, and deleting a mapped file's name succeeds on Windows. Cache-only opens report the
root `Failed` with `RootFailureKind.InUse`; other opens scan into a private
`mftlib-private-<guid>-<name>` temp file with delete-on-close, the same shape `CacheMode.Disabled` uses
with its `mftlib-cache-disabled-` prefix. The lock file itself is never deleted, because unlinking it
races another opener's create-and-lock; a leftover lock file matches no block-file pattern and
is re-locked in place.

### Observing a root's backing

Read `FileIndex.Status` and inspect `RootBlockStatus.CacheLocation`:

| Value | Meaning |
| --- | --- |
| `CacheLocation.OwnedCanonical` | This root's current block belongs to the canonical cache slot held by this index. |
| `CacheLocation.PrivateFallback` | This root's current block was scanned privately because its canonical slot was unavailable when the scan target was selected. |
| null | The block is not backed by a cache slot: `CacheMode.Disabled` is in effect. A failed or offline root has no `RootStatus.Block` to inspect. |

Ready blocks retain their backing classification, including when capacity is exhausted. This is
separate from `RootBlockStatus.Origin`: a canonical cold scan and a private
fallback scan both read `ProducedByScan`; a canonical warm start reads
`WarmStartedFromCache`.

A returned status is a point-in-time value. Reread `index.Status` after a
rescan. If the previous owner exits, an existing private block stays private
until a successful rescan publishes a canonical replacement. Acquiring the
slot while that scan runs does not relabel the old private block. A failed
or cancelled scan which retains the old block retains its backing status.
During a canonical rescan the old file may be temporarily renamed aside;
the backing classification describes its slot, not a path-existence guarantee.
A scan into the canonical slot that fails or is cancelled without producing a block
deletes its partial file before it returns, while its index still holds the slot's owner lock, and reports the
delete (or a failure to delete) through `FileIndexOptions.Diagnostics`; a file that sat in the slot before the
scan stays only while it still opens as a complete, valid block; a rescan's previous block
file is restored.

The value contains no PID, process name, or user, and PrivateFallback does
not assert that another owner is still alive. It describes backing only;
the ownership rules above govern contention and private-block lifetime.

## Deleting cached blocks

`CacheDirectory.DeleteCached(cacheDirectoryPath, roots = null)` is the
lock-safe way to clear cache blocks: it enumerates the directory the same way `InspectCached`
does, then for each candidate takes that block's owner lock non-blockingly and deletes the block
file only while holding it, so it is bound by the same ownership rule as `FileIndex` itself and
can never delete, rename, or unlink a block a live index still owns. A block whose lock is held
(or cannot be opened) reports `CachedBlockDeletionOutcome.InUse` and is left on disk untouched; a
delete that fails once the lock is taken reports `Failed` with the filesystem exception message.
Neither outcome stops the remaining candidates in the same call. A missing cache directory
returns an empty result, and an inventory entry that is already gone by the time its delete runs
is reported `Deleted`, an idempotent success rather than a failure.

Each attempt is a `CachedBlockDeletionResult`: the `CachedBlockFile` inventory entry that
identifies it, the `CachedBlockDeletionOutcome`, and a `FailureMessage` string that is non-null
only for `Failed`. Lock files are never deleted by this path, for the same create-and-lock race
reason as above, so a `*.mlix.lock` file survives every outcome. Consumers render or log `CachedBlockDeletionResult` values after the call returns.

`DeleteCached` has an internal overload taking
`Action<CachedBlockRejection>? rejectedFile` after the root selection.
Rejected entries never become deletion results and are always left untouched.
Supplying a null rejection callback disables reporting. The public two-parameter
method supplies null. A malformed file name is reported during eager enumeration, before
root filtering and canonical deletion, and a callback exception there aborts the call
before any canonical block is locked or deleted. A hashed directory-shaped name that no
selected root claims is identified only in an unfiltered call (`roots: null`); an explicit root selection
skips it before its lock or key is touched. The unfiltered call attempts the slot lock and reads the
file's stored key, and reports "Unreadable block root key." only when that key cannot be read or does not
derive the file name.

## Layout

Little-endian throughout. Every region boundary is 4096-byte aligned.

| Region | Offset | Size |
| --- | --- | --- |
| Header | 0 | 4096 (164-byte declared header, including alignment padding) |
| Rows | 4096 | `slot capacity * 32`, rounded up to a page |
| Sequence region | after rows | `slot capacity * 2`, rounded up to a page |
| Name entry table | after sequence region | `(entry capacity + 1) * 12`, rounded up to a page |
| Bucket directory | after name entries | `bucket count * 4`, rounded up to a page |
| Posting offsets | after buckets | `(entry capacity + 2) * 4`, rounded up to a page |
| Delta heads | after posting offsets | `bucket count * 4`, rounded up to a page |
| Delta entries | after delta heads | `(delta capacity + 1) * 12`, rounded up to a page |
| Name byte pool | after delta entries | `name pool capacity`, rounded up to a page |
| Link rows | after name byte pool | `link capacity * 32`, rounded up to a page |
| Link entries | after link rows | `link capacity * 16`, rounded up to a page |
| Link buckets | after link entries | `link bucket count * 4`, rounded up to a page |
| Posting rows | after link buckets | `(slot capacity + link capacity) * 4`, rounded up to a page |

Entry zero is reserved. The header stores the entry capacity `E`, the number of allocatable
entries excluding that reserved entry. The volume plan sets `E` from the slot capacity `S` (see Capacity), and a rescan
or growing walk can create a block with a larger independent `E`. Every region offset and size is computed
from the stored `S`, `E`, delta capacity `D`, pool capacity `P` and link capacity `L`. The posting and delta regions are
described in [Posting regions](#posting-regions), and the last three in [Link region](#link-region). A block with `L` zero
has no byte of them. The bucket count is the smallest power of two at least
`max(1024, ceil(E / 4))`. New bucket heads are zero.

## Header

| Offset | Field | Type | Notes |
| --- | --- | --- | --- |
| 0 | magic | u32 | `MLIX`, stored as `0x58494C4D` |
| 4 | format version | u32 | Mismatch means discard and rescan |
| 8 | producer kind | u32 | 1 = MFT, 2 = walk |
| 12 | flags | u32 | 1 = complete, 2 = capacity exhausted |
| 16 | volume serial | u64 | The full serial the file system reports; compared in all 64 bits |
| 24 | scan timestamp | i64 | UTC ticks; a value outside the `DateTime` range reports `InconsistentRegions` |
| 32 | row count | u32 | Highest used slot plus one |
| 36 | slot capacity | u32 | Rows region size, in rows |
| 40 | name pool used | u32 | Bytes |
| 44 | name pool capacity | u32 | Bytes |
| 48 | USN journal identifier | u64 | Zero for walk blocks |
| 56 | USN next USN | i64 | |
| 64 | generation | u64 | Change version: bumped once per applied mutation prefix that changes rows or emits changes (once per mutating batch normally, or once per mutating prefix when a refusal splits a batch across growth, parking, or a skipped unstorable record; a watch growth copies the current generation unchanged); a rescan starts its replacement block at the superseded block's value plus one (a first scan with no predecessor starts at 1); a warm start adopts the cached value. Read as `RootBlockStatus.Generation`; comparable only within one `FileIndex` |
| 72 | live row count | u32 | Rows in use and neither tombstoned nor delete-pending; low half of the 8-byte-aligned live-count word maintained by `BlockWriter` |
| 76 | live file count | u32 | Live files, counting each MFT file once; high half of the 8-byte-aligned live-count word beside the live row count, never computed by a pass over the rows |
| 80 | consumer FourCC | u32 | Four ASCII bytes in source order; zero means unspecified when version is also zero |
| 84 | consumer version | u32 | Opaque consumer-owned version; compared exactly |
| 88 | scan shape | u64 | Library identity of the row-shaping options; see [Scan shape](#scan-shape) |
| 96 | access-denied subtree count | u32 | Subtrees the walk producer could not enter; zero for MFT blocks |
| 100 | name entry count | u32 | Published entries, excluding entry zero |
| 104 | name entry capacity | u32 | Allocatable entries `E`, excluding entry zero; from `S` in the volume plan (at most `S`), or larger after independent growth |
| 108 | bucket count | u32 | `max(1024, ceil(E / 4))` rounded up to a power of two |
| 112 | posting base name count | u32 | `B`, the names that existed when the posting base was built; at most the name entry count |
| 116 | posting base row count | u32 | `offsets[B + 1]`, the row indices the base holds; at most the row count plus the link row count |
| 120 | delta entry count | u32 | Published delta entries, excluding entry zero; at most `D` |
| 124 | delta capacity | u32 | `D`, the allocatable delta entries, excluding entry zero; at least 1 |
| 128 | root row | u32 | Row index of the indexed root; 0 for walk, normally 5 for MFT |
| 132 | link capacity | u32 | `L`, the link rows the block can hold; zero for a block with no link region |
| 136 | link row count | u32 | Highest used link row plus one, removed rows included; at most `L` |
| 140 | free link row | u32 | Row index of the newest removed link row; zero when none is free |
| 144 | link change note | u64 | The last hard-link journal record begun; see [Crash state](#crash-state) |
| 152 | open boot identity | u64 | The boot under which a watch has the block open for link changes; zero while none has |
| 160 | link change in progress | u32 | Nonzero while one link add or remove is storing; an open rejects such a block |

The format version is 17. The declared header ends at byte 164 within a
4096-byte header page; the root key text follows it. A version mismatch rejects the block as `WrongFormatVersion`
before any later field is trusted: normal opens rebuild it, and cache-only opens decline the root and leave the block in
place. A volume filename identifies its root, so unfiltered `cache` can report `Invalid (WrongFormatVersion)` for a
block of another version and `cache --clear` can delete it. A hashed directory filename does not identify the root on its own.
If the stored key cannot be read at the current offset or does not match the filename, unfiltered inventory reports
`Unreadable block root key` and unfiltered clearing leaves the block in place. Passing the directory root explicitly
lets inspection report `WrongFormatVersion`; `cache --clear ROOT` can then identify the block by the selected root
and delete it under the slot lock without validating its contents. The capacity-exhausted flag means a change could not be stored
([Capacity](#capacity)). Every MFT block of this
version that a live scan produced, direct or through the broker, was scanned through a volume handle whose full 64-bit
serial matched the header's volume serial, checked before the first row was accepted, so that header serial is proof of
the volume the rows came from. A dump block opens no volume and obtains no serial (its header serial is zero): its
provenance is the dump file it was parsed from, which the block holds open until it is released.

`BlockWriter` is the only writer of row flags, so it keeps both live counts exact as it writes. The two counts sit
together at 8-byte-aligned offset 72 and are published and read as one atomic 64-bit word (`BlockHeader.WriteLiveCounts`
and `BlockHeader.ReadLiveCounts`), so a `FileIndex.Status` read overlapping a journal write never mixes counts from
different row transitions. A row write compares
the row's flags before and after: a slot that becomes live, or stops being live, moves the live row count, and a slot
that becomes or stops being a live non-directory row moves the live file count, including a live row rewritten in place
with a different directory flag. Marking a live row deleted (tombstone or delete-pending) lowers the live row count and,
for a non-directory row, the live file count in the same store. A file with several names counts once
([Link region](#link-region)). Every other writer member (rename, detach, metadata, scanned size,
subtree skipped) leaves the in-use, deleted and directory flags as they were. A copy into a grown block carries both
counts from the source header. Nothing computes either count by visiting the rows.

## Root key text

Page 0 holds the block's root key after the declared header, for every block:

| Offset | Field | Type | Notes |
| --- | --- | --- | --- |
| 164 | key text length | u16 | UTF-16 code units, 1 to 1965 |
| 166 | key text | UTF-16 code units | The volume letter (`C`) or the normalized directory path, without a trailing separator |

A reader accepts the key only when the count fits the page (`166 + 2 * count <= 4096`), the text
parses to a root key whose own text is exactly the stored text, and the file name equals the name derived from that key
and the header's volume serial. Malformed text reports `InconsistentRegions`; a name that is not the derived one reports
`WrongRootDirectory`. Either discards the block and cold-scans. The text is written once when the block is created and
never changes.

The path length limit follows from the page: `RootKey.FromDirectory` throws `ArgumentException` for a normalized
directory path longer than 1965 UTF-16 code units, so no walked root can produce a block whose key does not fit.

The complete flag is written last. A producer that dies mid-write leaves a block
without it, which a reader rejects. The write order holds on disk too: completion flushes the whole block with the
flag clear, commits the file, then sets the flag and flushes the header page (`BlockFile.FlushThenMarkComplete`), so a
power loss before the flag is written leaves a block without it, not a complete one with zeroed regions, and the next open
scans. The commit is `FlushFileBuffers` on Windows, because `FlushViewOfFile` neither flushes file metadata nor waits for
the drive's write cache: without it the drive could keep the header page and lose earlier pages, or the file's recorded
valid length could end before them. On Linux the ranges are flushed with `msync(MS_SYNC)` and the commit is an `fsync`, which is documented to flush the disk cache and metadata. The
header page is not committed again: losing the flag only costs a scan. A section the broker opened by name has no file to
commit there, so the host leaves it flushed and incomplete and the client commits and marks it
([broker lifetime](broker-lifetime.md)). The order covers what completion writes: a watch later updates rows, names and the
journal cursor in place, with no ordered flush.
Completion does not flush a block created delete-on-close (`BlockFile.DeletesOnClose`): no open outlives it and every mapping shares the page cache, so nothing
ever reads it back from disk. A block in the test-only memory store ([block store](block-ownership.md#block-store)) never
flushes either. A cached block flushes, and so does a section the broker opened by name unless the request asked for delete-on-close. A
[watch growth](watch-lifetime.md) publishes its replacement before the flush, so the file in the canonical slot stays
incomplete until the background flush ends. The running index does not read the flag of the block it publishes.

An incomplete block whose `L` is zero can be extended once to a final `L`. The operation extends the backing store,
replaces the block's view, publishes the new capacity in the header and reconstructs the cached offsets. Record rows,
sequence numbers, name entries, name buckets, posting offsets, delta storage, name bytes and the root key keep their
byte offsets and contents. The link rows, entries and buckets start empty, and posting rows remain unused until completion.
A final capacity of zero is a no-op. Extension requires a clear complete flag, zero link rows and free-link head, a zero
link-change note and open-boot identity, and no link change in progress. Rejection changes nothing. A failed extend or
remap leaves an incomplete block for the producer to dispose. The operation is single-writer and never sets the complete flag.

The root row is a row index, not a producer-independent constant. Walk
blocks assign the configured starting directory, which can be any directory and not
only a volume root, to row 0. MFT blocks preserve NTFS record indexes, so the
volume root is normally row 5. Readers begin root lookup and path descent
at this header value.

## Consumer cache identity

`FileIndexOptions.CacheTag` is an optional `CacheTag`, constructed from exactly
four ASCII characters and a `uint` version. The all-zero default means
unspecified, not match-any. Codes are case-sensitive and neither component is
interpreted by MFTLib. The tag carries only meaning the consumer owns and MFTLib
cannot see. The options that shape the rows are the library's to compare, as the
[scan shape](#scan-shape). For example:

    CacheTag = new CacheTag("GITW", 1)

Both fields are initialized before a block is marked complete, for initial
scans, rescans and private and `Disabled` blocks. The internal
`MftBlockProducer` delegate must copy `MftBlockProduceRequest.CacheTag` into the block it
creates; returning a differently tagged block is a producer failure.
`SyntheticMftProducer` in `MFTLibTestExtensions` does this for tests. The built-in
`BrokerMftBlockProducer` forwards it through the client-created block target.

After structural validation, warm opening compares both fields to the
requested tag before adopting the block or checking its journal cursor.
A mismatch records `BlockValidationResult.WrongCacheTag`, disposes and
best-effort deletes the rejected cache under its owner lock, then cold-scans.
With `CacheMode.ExistingOnly`, it instead leaves the block in place and reports `RootState.Failed` and
`RootFailureKind.CacheIdentityMismatch`. `RescanAsync` can recover that root.
Both paths emit a `Diagnostics` line identifying the stored and requested
tags. ASCII control characters in tag diagnostics are escaped.

`CacheDirectory.InspectCached` returns `CachedBlockStatus.CacheTag` for an
Available block. Invalid or InUse results have null tags because their headers
were not safely inspected. Cache filenames still contain only volume and serial.
The tag does not provide shared-cache multiplexing.

## Scan shape

The header's scan shape at offset 88 identifies the options that shaped the block's
rows. It is the first eight bytes, read as a little-endian u64, of SHA-256 over a
canonical byte encoding. Integers are little-endian, a flag is one byte (0 or 1), and
a string set is a u32 count followed by each string as a u32 UTF-8 byte count and its
bytes, deduplicated and sorted ordinally after folding. Every name or path string in
those sets is well-formed UTF-16, so the UTF-8 form is lossless: admission rejects an
unpaired surrogate in a pruned directory name or a pruned path before any cache work.
A pruned directory name pattern sequence is a u32 count followed by each distinct
`(Regex.ToString(), (uint)Regex.Options)` pair, sorted ordinally by pattern text and then
by numeric `RegexOptions`: each pattern text is written as its u32 UTF-16 code-unit count
followed by the little-endian u16 code units as given, and then its `RegexOptions` as a
u32 (`MatchTimeout` is excluded).

| Producer | Canonical encoding, in order |
| --- | --- |
| MFT | producer kind u32 (1); `MftScanOptions.IncludeFreed` flag; one-row-per-link byte (1) |
| Walk | producer kind u32 (2); pruned directory names; pruned directory attributes u32; `PruneDotDirectories` flag; pruned directory paths; pruned directory name patterns |

For a walk block, exact pruned names and pruned paths fold to upper-invariant on
Windows and stay as given elsewhere, matching the root's path comparison; regex pattern
text is never folded by the root comparison because each `Regex` carries its own
`RegexOptions`. Separators, relative segments, a trailing separator and existing 8.3 names in a path are
resolved, and its other names stay as spelled: a final space or period that `Path.GetFullPath` drops is kept, and a drive
or share path loses its `\\?\` prefix before it is compared with the configured root. Existing 8.3 names in the
configured root and pruned paths are expanded with or without the prefix. A path written with that prefix is otherwise
taken as written apart from a trailing separator: its relative segments and forward slashes are not resolved. Only paths equal to or beneath the configured root are
encoded, after rebasing them onto the resolved root, so equivalent alias and plain roots share
a shape and editing a pruned path under one root leaves every other volume's block valid.
MFT blocks ignore `FileIndexOptions.DirectoryWalk`, including
`PrunedDirectoryNamePatterns`. The MFT `IncludeFreed` value comes from the scan options of
`FileIndexOptions.MftSource`; an open with no source computes it as false.

The index computes the expected shape for each root and passes it to the producer in
`MftBlockProduceRequest.ScanShape`, or writes it itself for a walk block. A
custom `MftBlockProducer` copies the value into `BlockFileCreateOptions.ScanShape`, as it
copies the cache tag; returning a block with another shape is a producer failure.
`BrokerMftBlockProducer` forwards it through the client-created block target.

Warm opening compares the scan shape after the cache tag. A mismatch records
`BlockValidationResult.WrongScanShape`, disposes and best-effort deletes the block under
its owner lock, and cold-scans. With `CacheMode.ExistingOnly` the block stays in place and the root fails with
`RootFailureKind.CacheIdentityMismatch`, the kind a cache-tag mismatch reports, and
`RescanAsync` can recover it. Both paths emit a `Diagnostics` line with the stored and
requested shapes as sixteen hexadecimal digits. The shape has no public accessor, and
`CacheDirectory.InspectCached` does not report it.

## Row

A row represents one name in one directory. One 32-byte row per record slot, dense by record number, so row i is record i and there
is no lookup table. Row indexes from `0x80000000` are link rows, which have the same 32 bytes in a region of their own
([Link region](#link-region)). A reader resolves an index of either region through `BlockFile.RowAt`, whose record path
costs the one comparison a bounds check needs.

| Offset | Field | Type | Notes |
| --- | --- | --- | --- |
| 0 | parent row | u32 | Row index of the parent; the root points at itself |
| 4 | attributes | u32 | Source attributes with the Win32 directory bit derived from the row flags |
| 8 | name identifier | u32 | Index into the name entry table; zero means no name (descriptor word low 32 bits) |
| 12 | reserved | u16 | Zero (descriptor word bits 32..47) |
| 14 | row flags | u16 | 1 in use, 2 directory, 4 tombstone, 8 size unknown, 16 subtree skipped, 32 last-write time unknown, 64 delete-pending, 128 has other links, 256 rename pending, 512 size estimate (descriptor word bits 48..63) |
| 16 | size | i64 | Last observed bytes; zero for directories and rows without an observation |
| 24 | modified | i64 | UTC ticks of the last-write time a scan observed; zero for last-write-unknown rows |

The size and modified columns hold only what a producer observed. A journal record carries neither a size nor
a last-write time, only its own event time (`FileChange.Timestamp`), which is never stored in the row. The
journal therefore marks observations unknown instead of replacing them, and a row flagged unknown reads
`DateTime.MinValue` as its last-write time:

| Journal event | Size | Modified | Attributes |
| --- | --- | --- | --- |
| Create, or hydration of a row the index never had | zero, size unknown, no estimate | zero, last-write unknown | from the record |
| `DataOverwrite`, `DataExtend` or `DataTruncation` | size unknown, keep any observation as an estimate | zero, last-write unknown | from the record |
| `BasicInfoChange` | kept, with its flag | zero, last-write unknown | from the record |
| Rename, move or close alone, or any reason not listed above | kept, with its flag | kept, with its flag | from the record |

`IndexRow` and `FileEntry` read the same three size states:

| Size flags | `IsSizeKnown` | `Size` | `LastObservedSize` |
| --- | --- | --- | --- |
| Neither | true | observed bytes | observed bytes |
| `SizeUnknown` alone | false | 0 | null |
| `SizeUnknown` and `SizeEstimate` | false | 0 | observed bytes, possibly zero |

The writer publishes the two flags together. A second content change keeps the same estimate;
even a truncation reports no new length. A change to a row with no observation cannot produce
an estimate. All live names of one file receive the invalidation, and an added link copies both
flags and the size. A cache reopen preserves them. Reusing a slot for a new file discards the
prior observation. A rescan supplies the replacement block's own observations.

Both scan and journal writes derive `FileAttributes.Directory` (`0x10`) from `RowFlags.Directory`.
All other attribute bits, including raw high bits, are preserved. Some directories carry `0x10000000` in
`$STANDARD_INFORMATION`, so a scan stores it; journal records do not carry that bit, so an applied record drops it. A cold scan or rescan applies this
projection to directories in existing caches written before the projection was introduced.

A rename record that also carries a content or `BasicInfoChange` reason invalidates as that row says. A reason a record repeats from its open cycle never invalidates twice, and a close record that reports nothing new
only refreshes the attributes. A rescan writes the producer's observations and clears an unknown flag only
for a row and field whose producer obtains a known value. An MFT record with
no usable size remains size-unknown, one whose last-write time is zero, negative or past year 9999 is stored
last-write-time-unknown, and a walk root or entry whose
last-write time cannot be read or represented remains last-write-time-unknown. A last-write range
query excludes every row flagged last-write-unknown, as a size range query excludes size-unknown rows.

Two freshness limits follow from what NTFS writes to the journal:

- **Parent directory last-write time.** Each journal record applies to its own `RecordNumber`; the record's
  `ParentFileReferenceNumber` locates the parent directory for path and child attachment, never to update or
  invalidate the parent row, and a child's event timestamp is never substituted into the parent's modified column.
  Creating, renaming or deleting a child need not emit a separate journal record for the parent directory, so a
  watched directory's `LastWriteTime` and `IsLastWriteTimeKnown` stay unchanged even when NTFS updates the
  directory's modification time on disk. A consumer that needs the current directory time must stat the
  directory or rescan.
- **Open-handle write coalescing.** NTFS coalesces repeated changes of the same kind on an open handle until
  close. When a writer's initial modification preceded the armed or applied cursor, further writes on that handle
  can change the file's size and last-write time on disk with no further journal record until close, so a watched
  row and a fresh scan can each hold a different known size or time. When a close record carrying data or
  basic-information reasons arrives as the first relevant record for that open cycle after the cursor, it
  invalidates the affected columns as the table above says. Where current metadata is required, take a fresh
  observation or rescan after writers close.

A deleted row has the in-use and tombstone flags together, whatever deleted it: a journal delete sets
tombstone on a live row, and a scan that imports freed records writes the same two flags, so
`LiveRowCount` and `LiveFileCount` exclude both. A freed row whose parent chain verified at scan time keeps its parent
row. Any other freed row is detached: its parent column holds `uint.MaxValue`, no row has that index,
so it is nobody's child, its parent walk ends at once and its path is its bare name.
Every descendant of a detached row also renders without the root prefix: `detached/child.bin`
for a dump, or the same name chain with host separators for a host root. Any out-of-range parent
link ends path rooting this way, so no path claims ancestors above the broken link. A reader
treats a parent link as broken in the same way when the row it names lacks the in-use flag or the
directory flag. Every row a producer writes carries the in-use flag, deleted and freed rows
included, so this rejects exactly a slot no producer wrote, whose zero parent column would
otherwise lead to row 0, and a live file a child still names, while the walk keeps passing
through tombstoned, delete-pending and trusted freed directories. The rule applies at read time,
so blocks already on disk render this way without a rescan.
A held-handle delete into `$Extend\$Deleted` interns the pre-move full path into the row's name column and sets the delete-pending flag (64), hiding the row from every query, `LiveRowCount` and `LiveFileCount`, and completes to a tombstone on the later `FileDelete` record (materializing the deleted path verbatim from that column and restoring the bare file name from its last segment without walking the parent chain); a row is delete-pending only when its name column holds the full pre-move path, and if interning fails, or the posting delta has no room for the new name's association, the writer refuses the transition without changing the row (the journal caller flags or grows the block and emits no `DeletePending`). Each name change here, the full path on the way in and the restored bare name on the tombstone, appends a delta entry like a rename, so a tombstoned row stays reachable by its name even after a posting rebuild while it was pending; the integrity check still skips delete-pending rows. Only a create
reuses a deleted row's slot; the journal never edits or renames a delete-pending or tombstoned row, and never deletes a tombstoned row again.

Freed records are opt-in: `MftScanOptions.IncludeFreed` (default false) makes a cold scan of a
live volume, direct or through the broker, import them, and the dump source never does. Each freed record keeps one name and has no link rows. A freed
row's parent chain verifies when every parent through the root is a directory whose stored
sequence equals the sequence the child's name referenced, or is one higher when that parent was
freed too (16-bit wraparound), within 16383 components and without a cycle. Queries return
deleted rows only when `SearchQuery.IncludeDeleted` is true; `FileIndex.Find`, `FileIndex.RootEntry`
and `FileEntry.Children` return live rows only.

Deleted rows are reverse-indexed by parent slot in memory only. `DeletedChildLinks`, owned by `BlockFile`, is built lazily once per block, kept current at every row write, rename, tombstone and detach, and consulted when a journal create reuses a slot, so only that slot's deleted descendants are detached. Each parent holds a hash set of its deleted children, so linking and unlinking a row is constant time however many deleted siblings share the parent. The index is not persisted in the block format: a block opened from a cache file carries no links until the first create that needs them.

Name identifier, reserved bits, and row flags sit adjacent at byte offset 8 to form
an 8-byte aligned 64-bit descriptor word. Rows are 32 bytes and the row region
starts at 4096 (a 4 KB boundary), so byte offset 8 in every row is 8-byte
aligned. A rename or flag update publishes via a single atomic 64-bit store
(`FileRow.WriteDescriptorWord`) without tearing.

The read rule is narrower than the write rule, and the difference is the whole
point of the layout:

- **Read the name identifier with one `FileRow.ReadDescriptorWord` on a live
  block.** Resolve that identifier through its immutable name entry, which supplies
  the byte offset, character length and encoding together. A rename publishes either
  the old identifier or the new one.
- **The flags may be read on their own.** The field is 2-byte aligned, so it
  cannot tear by itself, and the scan loops read it directly through `IsInUse`,
  `IsDirectory`, `IsDeleted`, `SizeKnown` and `SubtreeSkipped`. Pairing such a
  read with a separate name read is safe because entries and the name pool are append-only: a
  span built from a descriptor that is one rename stale still points at valid,
  immutable characters. Routing the flag predicates through the descriptor word
  would cost a 64-bit read plus three shifts per row on the hottest loop in the
  library and buy no correctness.
- **Every write goes through `FileRow.WriteDescriptorWord`**, including a write
  that only means to change the flags, which must round-trip the name identifier
  through the same call.
- **A `BlockWriter` operation and `BlockFile.Dispose` never overlap.** Every
  writer operation holds a block access scope for its full duration; disposal
  refuses new scopes when it begins and waits for outstanding ones before
  unmapping the view. A writer that arrives after disposal began fails with
  `ObjectDisposedException`, never a torn or unmapped access. The raw
  `BlockFile` properties are not part of this guarantee: their check-then-use
  pattern protects a single owner, and readers are expected to hold a snapshot
  borrow instead.

## Sequence region

One `ushort` per row slot, densely stored after the row region and before the
name entry table. The sequence region stores one sequence number per slot so readers can
derive a 64-bit file identifier in the form `(sequenceNumber << 48) | recordNumber`.
For slot capacity *N*, the region uses `N * 2` bytes, then aligns to 4 KB like all
other block regions.

## Link region

A file's first name is its record row. Every other name of the file is a link row, so each name has
its own parent, size, attributes and times. Every name of one file shares its record and sequence number.

A link row's index is `0x80000000` plus its position in the region. Record slots stay below that value, so growing the
record region renumbers no link row and a handle to one stays valid. No index reaches `0xFFFFFFFF`, the detached parent.
A parent link always names a record row, because a directory has one name.

Each link row has a 16-byte entry at the same position:

| Offset | Field | Type | Notes |
| --- | --- | --- | --- |
| 0 | file record number | u32 | The record row of the file |
| 4 | reuse counter | u32 | Raised each time the slot is given to another link |
| 8 | next | u32 | Row index of the next link row in the same bucket, or of the next free one once this row is removed; zero ends the chain |
| 12 | file sequence number | u16 | The file's NTFS sequence number |
| 14 | reserved | u16 | Zero |

The bucket of a file is `record number & (link bucket count - 1)`, and a bucket head is the row index of its newest link
row, or zero. The link bucket count is not stored: it is zero for `L` zero, and otherwise the smallest power of two at
least `max(1024, ceil(L / 8))`.

**Flags.** Has-other-links is set on a record row exactly while the file has link rows, also after the record row's own
name was deleted, so a file with one name costs one bit test and no chain read. A rewrite of the slot keeps it. It is
always set on a link row, even one that is the last name of its file. Rename-pending marks the row whose old name a
rename record gave. The store that gives the row its new name, or deletes it, clears the flag.

**Changes.** `BlockWriter.TryAddLinkRow` requires the supplied sequence number to equal the file's record-row sequence
number, takes the newest removed slot, else the next unused one, and refuses with `WriteRefusal.Links` when there is
neither. `BlockWriter.MarkTombstone` on a link row marks it deleted, unlinks it and
puts it on the free chain; its name, parent and file stay readable until the slot is reused. Deleting the record row
while link rows survive marks that row only: nothing is promoted. A freed or deleted name is never added as a link row.
The other row writers take an index of either region.

**Handles.** A `FileEntry` holds the reuse counter of a link row where it holds the sequence number of a record row, so a
handle to a removed link is superseded, not redirected, once the slot is reused. A query handle reads the file's record
and sequence numbers from the entry when asked for them, the sequence number first and then the record number and the
counter as one aligned word, and discards them when the counter has moved; a handle minted for a `FileChange` on a link
row captures the file's record and sequence numbers at the mutation so its `RecordKey` stays readable after slot reuse.

**Counts.** A live link row counts in the live row count. The live file count counts a file once while any of its names
is live, so only a file's first live name adds to it and only its last one takes from it.

**Queries.** Every query returns link rows as ordinary rows. Postings list them, for exact-name queries, sparse substring
and glob queries and path lookups; a pass over the row table reads the record rows and then the used link rows.
`SearchQuery.OneRowPerFile` needs only the record number each link entry holds ([query lifetime](query-lifetime.md)).

**Validation.** The writer trusts no chain. A head or next that is not a used link row, a row of another bucket, a
removed row in a bucket, a cycle, a flag with no row, a row with no flag and a free head that names no removed row each
write a `Diagnostics` line and throw `InvalidDataException` before anything changes. A walk assumes that nothing else
changes the region, so its caller holds the write gate. Adding a file's first link row also walks its bucket for a row
whose flag was lost, except while a scan adds the names it read: its link region starts empty and every add flags the
record row. Tests run the full pass through `LinkRegionIntegrity` in
`MFTLib.Tests/TestSupport`.

### Crash state

NTFS writes the same journal record for an added and a removed link, so applying one again after a crash cannot be
decided from the rows alone. Three header fields cover it.

- **Link change note.** Before a hard-link record is applied, `BlockWriter.NoteLinkChange` stores the journal position and
  then the note, `(USN + 1) * 2` plus one for an add. A batch follows the note for the record with that USN only when the
  journal position still stands on it as the batch begins, which makes the batch a replay. Zero is no note.
- **Journal position.** A new-name record of a file with several names also stores its own position before it changes
  the rows. A replay therefore never starts before the last name change begun on such a file, and that one is safe to
  repeat: a rename finds its row by the rename-pending flag, and without a flag it finds the new name in place. Records
  of files with one name are safe to repeat from any earlier position.
- **Open boot identity.** `BlockWriter.MarkOpenForThisBoot` stores the running boot and commits the header page. The
  journal mutator calls it before the first record it applies. Releasing the block's
  mapping clears it (`BlockFile.TryCloseCleanly`): the block is written out and committed first, and a failed flush keeps
  the mark and sends a `Diagnostics` line. A power loss can keep later pages and
  lose earlier ones, so an open rejects a block marked by another boot as `Incomplete`. A killed process loses nothing it
  wrote to the mapping, so the same boot accepts it. The identity is `KUSER_SHARED_DATA.BootId` plus one on Windows.
  Linux folds the UUID from `/proc/sys/kernel/random/boot_id`, and macOS folds the UUID from
  `sysctlbyname("kern.bootsessionuuid")`. A boot that cannot be named never matches.
- **Link change in progress.** Set around the stores of one add or remove, and around deleting any name of a file with
  several, whose row and counts are separate stores. A process killed between them leaves it set, and
  validation rejects the block as `InconsistentRegions`. It is not a header flag, because a background flush sets those
  while a watch writes.

### Journal rules for link rows

Every MFT scan writes every name, so a missing name identifies an addition. A file with only
its record row takes the single-name path except on a hard-link change.

A record finds its row by record number, then parent, then exact name: NTFS records the stored spelling, also of a link
removed under another case or by its 8.3 name. A record whose sequence number differs from the file's changes nothing,
unless it creates a file, which first deletes the link rows of the record's previous file and reports each.

| Record | Effect on a file with several names |
| --- | --- |
| Hard-link change, the name has a row | Delete the row; `Deleted` |
| Hard-link change, it has none | Add a link row with the size, times and attributes of another row of the file; `Created` |
| Hard-link change of a file with no row | Nothing is written; counted and reported to `Diagnostics` |
| Hard-link change under `$Extend\$Deleted` | Finish a delete-pending row of the file; `Deleted` |
| Old name | Set rename-pending on that row and clear it on the others |
| New name, a row is flagged | Move the row; `Renamed`. If another row has the name, delete the flagged row; `Deleted`. Under `$Extend\$Deleted`, make it delete-pending; `DeletePending` |
| New name, no row is flagged | Add the name unless it has a row; `Created` |
| Data, attribute or time change | Update every live row; one `Modified` for each |
| Delete | Delete every remaining row; one `Deleted` for each |

- A file with one name keeps the older rules: a new name renames its one row, whether or not an old name came first, so
  an old name sets no flag on it.
- A hard-link record is handled by that reason first, because it can repeat the create or new-name reason of its cycle.
  Every one is a change, never an echo: NTFS closes the cycle with each.
- A record that also brings a new data or attribute reason reports `Modified` for the rows its name change did not report.
- The record that finishes a delete-pending name gives its name under `$Deleted`, which no row holds. With several such
  names it finishes the first one found; all of them have left their folders by then.
- With no flagged row the journal does not say which row lost its name, so none is touched. This happens only when an
  earlier record of the file could not be stored.
- A refusal in the middle of a delete keeps the events of the rows already deleted; the record applied again finds the rest.

### Names at the armed position

These rules are exact only from rows that match the journal position replay starts at, and a scan reads each file some
time after the position it was armed at. `ScanWindowUndo.TryRestore` takes one file back: from the names NTFS gives for
it, the file's last USN in the same answer, and its journal records since the armed position, it undoes each name record
up to that USN. The broker supplies these inputs before posting construction.

- A create in the window leaves no name, and a file the scan wrote no row for stays without one.
- An answer later than the records reach is `RecordsEndTooEarly`: the caller reads the journal further.
- Whether a rename's target existed before it can stay open. The restored names then lack it, unless the file would be
  without a name at some record. Replay ends in the same names either way.
- Records that do not lead to the answer are `Contradictory`. The broker retries that query once, then rejects a second contradiction.

## Capacity

The volume plan clamps the row estimate to 1,717,986,917 rows, then sets slot capacity `S` to the estimate plus
25 percent or 65536 rows, whichever is larger. Entry capacity `E` starts at `S` for `S` up to 2,000,000 and adds one entry per five slots beyond that,
because interning leaves distinct names at 9 to 61 percent of rows (the large volumes sit at the low end). The name byte pool reserves
`P = pageAlign(max(1 MiB, 24 * S))`, with no second headroom, clamped to 2147479552 bytes (`0x7FFFF000`) so every
pool span length fits an `int`. One planner serves the MFT and walk producers. The reservation is generous:
measured use is 2.7 to 15.2 bytes per slot.

Delta capacity is `D = max(65536, ceil(S / 8))`: every journal name change consumes one delta entry, so the
reservation follows the slots, and the figure is calibrated by measuring appends per day on a watched volume.

A new MFT scan starts with `L` zero. A replacement plan keeps only an explicit link minimum from its predecessor;
slot growth never inflates `L`. A walk block also has `L` zero. `S` and `L` together stay at or below 2147483647.

For a scan that accepts `U` links, final link capacity is zero when `U` is zero, and otherwise
`min(clamp, max(U + 4096, ceil(5 * U / 4)))`, evaluated in checked 64-bit unsigned arithmetic. The clamp is the capacity
that fits beside `S` under the combined row limit. Every populated region before the link rows keeps its offset for every
final `L`; the posting rows, which are built after link finalization, follow the link buckets.

A producer that exhausts rows, name entries or name bytes sets the capacity-exhausted flag; a full delta never sets
it, because a watch growth rebuilds the posting base, which empties the delta. A clear flag asks for no growth, even
when a region is full. With the flag set, the header identifies the exhausted regions: entries are exhausted when
`NameEntryCount >= E`; the pool is exhausted when at most 510 bytes remain; link rows are exhausted when `L` is not zero,
all are used and none is free; and rows are exhausted when `RowCount >= S`, or when no other region is exhausted. The posting rows region cannot exhaust (the base holds at most one entry per slot and link row) and neither can the
posting offsets (`B <= E`). The row fallback covers a write at a record index
past `S`, which leaves `RowCount` below `S`. A name of at most 255 UTF-16 units needs at most 510 bytes plus one
alignment byte, so a pool refusal always leaves at most 510 bytes. When a row refusal coincides with entry or pool
exhaustion, rows keep the volume plan: fresh MFT geometry already covers every current record.

A rescan computes the volume plan, then doubles only the exhausted regions and applies those values as independent
minima. Slot and delta capacities clamp at 2147483646, leaving room for reserved entry zero in the int-indexed entry
span; the entry capacity clamps at 2147483645, leaving room for the reserved zero and the end word of the posting
offsets; the pool clamps at `0x7FFFF000`. Every other region keeps its volume-plan value. For MFT, the index sends
these minima to the producer, which combines them with fresh volume geometry where that geometry is known.

A directory walk grows the same way without starting again: FileIndex creates a replacement at a
`<block>.growing-<guid>` sibling with only the exhausted regions doubled, and `BlockCopier` copies the used rows,
sequence numbers, name entries and name bytes into it region to region, with no managed staging. The exhausted block
is then disposed and deleted, and the replacement is renamed into its place. A delete-on-close block (private or
cache-disabled) is never renamed: its replacement is created at a `<block>.grown-<guid>` sibling and stays there, because
outside Windows such a block is unlinked at creation and has no path to rename. Row indices and name identifiers are
unchanged; bucket chains are copied when `E` is unchanged and rebuilt for the replacement `E` otherwise, the
replacement's posting base is built when the walk completes (the copy carries no posting data),
and the walk continues from its frontier without reading a directory twice. Growth is geometric,
so copies are bounded. Only a tree that still cannot fit at the clamps publishes an exhausted block.

A cold or rescan MFT production grows name regions by running the scan again, because its records stream from the volume or dump
and cannot be copied out of a half-written block. When the finished block is flagged with entries or pool exhausted
and rows not exhausted (`RowCount < S`), the producer disposes the block, deletes its file (a delete-on-close block deletes
itself), and scans again with minima of `E = S` (or `E` doubled when `E >= S`) for exhausted entries and `P` doubled for an
exhausted pool, up to their clamps. This covers the local, dump and
broker producers; for a broker the client creates a new section and sends a new ArmAndScan, so the retry arms a fresh journal
cursor. Link capacity is planned from the accepted preflight and a later link refusal is an internal error, never a retry.
The attempt that exhausts entries or pool
stops consuming slices at once (the row writer stops, and disposing the slice source stops the streaming parse at its
next slice and waits for it), so the saving includes the rest of that attempt's volume or dump reads, row writes and
posting construction; the stopped block is discarded, skips its freed-row trust and extension-size passes, and a pool that still cannot hold the names takes further doubled retries. Row exhaustion alone never stops a scan early:
the scan reads on, counts the skipped records and publishes the flagged block. A scan therefore publishes an incomplete
block only for row exhaustion or at the clamps. A custom `MftBlockProducer` that returns a flagged block is not retried: its flag stays and a rescan grows it as above.

A watched block grows while the watch runs ([Watch lifetime](watch-lifetime.md), "Growth"). The journal apply stops
at the first record the block refuses and copies the block into a replacement planned for the refusing region, then
applies that record on the replacement. No region ever shrinks:

- Rows (a record at or past `S`): the volume plan for `max(record + 1, RowCount)`, so `S` becomes the record plus
  25 percent or 65536 rows, and `E`, `P` and `D` re-plan from the new `S` but keep their current values when those
  are larger.
- Name entries or name bytes: the copy compacts names first (below), and that region doubles, up to its clamp,
  only if it is still more than half full after compaction; otherwise it keeps its capacity. Either way at least
  half of it is free afterwards, so the growth cannot recur at once. At its clamp a region that cannot double keeps
  its capacity while the referenced names leave room for one more name (an entry, or 511 pool bytes); only when the
  referenced names alone fill the clamped region is the refusal final.
- Link rows: `L` doubles, or becomes 4096 when it was zero, up to what fits beside `S`. At that clamp the refusal is final.
- Delta: `D` doubles on each delta growth until it reaches `S`, then stays; the rebuilt posting base empties the
  delta either way.

The copy keeps row numbers and sequence numbers, and every link row with its index, reuse counter and place on the free
chain (the buckets are copied when their count is unchanged and relinked otherwise). It carries every header field that describes the
data (the journal cursor at the refused record, the link change note, the open boot identity, the generation, the counts, the scan timestamp, cache tag and scan
shape, and the capacity-exhausted bit if set), and builds a fresh posting base. It
keeps name identifiers unless it compacts.

**Name compaction.** Names are interned once and never removed from a block, so journal churn (temporary files,
lock files, renames) leaves names no row references. Every watch growth first marks the identifiers its rows
reference in one pass over the descriptor words, into a bitmap of `NameEntryCount` bits held outside the managed
heap. A name is unused when no record or link row's descriptor word holds it, whatever the row's flags: a tombstoned, delete-pending
or freed row keeps its name, so no row reads differently afterwards. The copy compacts when the refusing region is
the name entries or the name pool, or when unused names are at least one eighth of the stored names (so a delta or
slot growth also sheds them); otherwise it copies the name regions verbatim. A compacting copy stores only the
referenced names into the replacement, in ascending old-identifier order, keeps an old-to-new identifier map outside
the managed heap, rewrites each copied row's descriptor word, links the bucket chains for the replacement `E`, and then
builds the posting base from the rewritten rows, so the base name count `B` is the compacted count. Nothing outside
the block holds a name identifier: handles hold a row and a sequence number, and every reader resolves a row and its
name on one mapping ([Query and writer lifetime](query-lifetime.md)), so the renumbering is invisible. The thresholds
are `WatchGrowthPlan.UnusedNameShareDenominator` (8) and `WatchGrowthPlan.FullNameRegionShareDenominator` (2).
Walk growth always copies verbatim: a walk interns each name for the row it writes and never renames, so it
has no unused names to drop.

A record no growth can store is skipped whole and sets the capacity-exhausted flag: a record or parent number above
32 bits, a region at its clamp, a record refused again by the same region right after its own growth, or a growth
that failed (an I/O error ends growing for the rest of that batch). So the flag means at least
one change could not be stored; a full region alone never sets it, because the watch grows the block instead. The
watch reports the first such skip of a lineage once as `WatchFaultKind.CapacityExhausted`
([Watch lifetime](watch-lifetime.md), "Cannot grow"). The volume remains Ready, queryable and watched. Read
`RootBlockStatus.IsCapacityExhausted` to offer a rescan. The flag remains until a successful rescan publishes a
replacement without it; failed or cancelled rescans retain the old block and its flag. A flagged block warm-opens
and its watch starts normally, with no event: the flag is read through the status.

## Name entries, byte pool and hash chains

Names are interned by exact spelling: two rows share a name entry exactly when their names are equal as ordinal
UTF-16 text, so `Makefile` and `makefile` are two entries and a case-only rename interns the new spelling and swaps
the row's identifier. Peers that kept the old spelling keep it, because entries are immutable. Each nonzero
identifier selects one append-only 12-byte entry:

| Entry offset | Field | Type | Meaning |
| --- | --- | --- | --- |
| 0 | pool byte offset | u32 | Offset within the byte pool |
| 4 | length and encoding | u16 | Low 15 bits: UTF-16 code-unit count; high bit: UTF-16 encoding |
| 6 | hash tag | u16 | High 16 bits of the name hash |
| 8 | next identifier | u32 | Previous head of this bucket; zero ends the chain |

An all-ASCII name stores one byte per character (0 through 127). Any other name, including one with an unpaired
surrogate, stores UTF-16LE, starting at an even byte offset; pool usage includes alignment padding. Maximum
name length is 32767 UTF-16 code units. `FileEntry.Name` constructs a string from either encoding exactly as written.
`IndexRow.Name` borrows UTF-16 text directly or uses the enumerator's reusable character buffer for ASCII text.

The stable hash is FNV-1a 64 over the little-endian UTF-16 units after the one fold routine: invariant simple
uppercase per UTF-16 unit, with `Rune` casing for a valid surrogate pair and an unpaired surrogate folding to
itself. Every casing of a name therefore hashes alike and shares one chain and one tag. A bucket is
`hash & (bucket count - 1)`. An exact lookup walks the bucket's decreasing identifier chain, compares the tag, then
compares the text ordinally; hash and tag collisions never establish identity without comparing the text.

The single writer runs under the root's existing write gate. On a hit it reuses the identifier, even when storage is
full. On a miss it checks pool and entry capacity, writes the bytes, writes the whole entry with its previous-head
link, publishes pool usage and entry count, and finally publishes the bucket head with a volatile write. Readers
acquire the published count or head before reading the immutable storage. The row descriptor is published afterwards
in one aligned 64-bit store. An interruption before bucket publication leaves unreachable storage, not a link to
unwritten bytes. Entries and bytes remain valid after rename or deletion; only a watch growth's compacting copy
(see Capacity) leaves unused ones out of the replacement block.

### Validation

| Stage | Checks |
| --- | --- |
| Eager at open, constant cost | Magic and version, total size, `RowCount <= S`, `NameEntryCount <= E`, `NamePoolUsed <= P`, `NamePoolUsed >= NameEntryCount`, the bucket count the formula gives for `E`, `L` within what fits beside `S`, the link row count `<= L`, the free link row zero or a used link row, no link change in progress, `D >= 1`, `DeltaEntryCount <= D`, the posting base name count `<= NameEntryCount`, the posting base row count `<= RowCount` plus the link row count, an open boot identity that is zero or the running boot's, root key, file name, producer, cache tag, scan shape and a scan timestamp within the `DateTime` range. Section validation in the broker (`BlockHeader.ValidateSection`, on a private header copy) shares the magic, version, geometry and name-region checks and adds the exact equality of the mapped length with the total block size; it omits completion, the open boot identity, volume serial, cache tag, root key, file name, producer, scan shape and scan timestamp (the time is stamped at completion), which later checks cover. The four name-region facts report `BlockValidationResult.InvalidNameDescriptor`; the other geometry and posting checks report `InconsistentRegions` |
| Eager on a produced MFT block, constant cost | `MftBlockProduceRequest.ValidateProducedBlock` runs when the MFT producer returns, before the index adopts the block, and on a block that exhausted a region, before growth discards it and retries. It runs `BlockHeader.Validate` on a copy of the header (magic, version, completion, volume serial, cache tag storage, geometry and posting bounds, root row within `RowCount`, name regions, scan timestamp, and a length of at least the total block size) and requires `RowCount > 0`, producer `Mft`, and the request's cache tag and scan shape. It does not check the root key or file name. A failure disposes the block, deletes its file and throws `InvalidOperationException` |
| Lazy at each read | `NamePool.Read`: the identifier is within the published entry count, the length is nonzero, the offset plus bytes lie within the used pool, and a UTF-16 offset is even. A failure writes a `Diagnostics` line naming the block, the identifier and the failed check, then throws `InvalidDataException` to the query. A chain walk requires each identifier within the published count and each `Next` strictly smaller (a failed step ends the walk as not found, and a mismatched tag skips without reading the entry), and validates each candidate entry through `NamePool.ReadEntry`, writing a `Diagnostics` line and throwing `InvalidDataException` on a corrupt entry |
| Lazy at each posting read | Posting offsets satisfy `offsets[n] <= offsets[n + 1] <= posting base row count` and each posting row is below `S` or a row of the link region; a violation writes a `Diagnostics` line and throws `InvalidDataException`, as `NamePool.Read` does. A delta walk requires each index within the published delta count and each `Next` strictly smaller; a failed step ends the walk as not found |
| Run only by tests | Tag correctness, bucket membership, reachability, ASCII validity and per-name rehash, and the posting invariants: ascending base lists, `offsets[B + 1]` equal to the base row count, every delta entry in the head `nameId & (bucket count - 1)`, and every row with a nonzero name listed by its name's base list or delta chain. A corrupt chain can only cause a missed exact match or a duplicate entry, never an out-of-bounds read. Tests run the full passes through the checkers `NamePoolIntegrity` and `PostingIntegrity` in `MFTLib.Tests/TestSupport` |

Nothing is rebuilt or rehashed at open: `BlockFile.Open` touches no name entry, bucket or pool page, and an MFT
warm start touches none either; a walk warm start (and `CacheDirectory.InspectCached` for a walk
block with rows) reads row zero's name entry to verify or report the walked root directory, rejecting a corrupt
entry as `InvalidNameDescriptor`. The writer trusts the chains it finds; a block written by MFTLib under the
owner-only cache directory is the only input, and the next rescan rewrites it.

## Posting regions

Four regions answer "which rows hold this name" without reading the row table: an immutable **base** in
compressed-sparse-row form and an append-only **delta** chain. A posting is a hint. A reader accepts row `r` for name
`n` only when one `FileRow.ReadDescriptorWord` of `r` still holds `n`, so renames away, slot reuse and deletes write
nothing to the posting regions.

| Region | Contents |
| --- | --- |
| Posting offsets | u32 `offsets[0 .. B + 1]`. Name `n` (1 to `B`) owns base slots `[offsets[n], offsets[n + 1])`; `offsets[0] = offsets[1] = 0`. Names interned after the base was built (`n > B`) have no base list |
| Posting rows | u32 row indices grouped by name identifier, ascending within each name, link rows after record rows. Rows holding name zero, gap rows and rows never written are not listed; freed and tombstoned rows are |
| Delta heads | u32 newest delta entry for each head, one head per name bucket. Zero is an empty chain. The head of name `n` is `n & (bucket count - 1)`, the identifier rather than the hash, so the writer needs no hash |
| Delta entries | 12-byte `{ row u32, name identifier u32, next u32 }`; entry zero is reserved. `next` is strictly smaller than the entry's own index, or zero |

`BlockWriter.Complete` builds the base before it flushes and sets the complete flag (except for a block a re-runnable producer is about to discard, which is never read), by a two-pass counting sort over the descriptor
of every row: count the rows per name, turn the counts into list starts, then place each row at its name's next slot.
Rows are visited in ascending order, so every list is ascending with no sort, and no array proportional to the block is
allocated on the managed heap. `Complete` takes a `CancellationToken` that is observed every 4096 rows in both passes;
a cancelled build leaves the complete flag clear, so the block is rejected like a producer that died. The broker publishes
the processing step `posting build` at the start of each pass and every 1,048,576 rows, so the 30-second
processing-progress rule holds on a huge volume. A `Complete` on a block completed before clears the flag, rebuilds the
base from the rows and restarts the delta chain empty.

The base needs no stored "built" flag: an incomplete block is rejected, and a complete block that is read has its base. The
writer keeps an in-memory `PostingsBuilt` bit, set by the posting build, by opening a complete block and by adopting a
broker-completed section; a journal name change appends a delta entry only while it is set. The base is never rewritten
after completion. A rescan, a directory walk's completion or a watch growth builds a new base in the replacement
block; after a compacting watch growth the base name count is the compacted name count.

The journal appends in four writer members: `BlockWriter.TryWriteRow`, `BlockWriter.TryRenameRow`,
`BlockWriter.MarkDeletePending` (the full pre-move path) and `BlockWriter.MarkTombstone` when it completes a
delete-pending row (the restored bare name). Each appends only when a row's name identifier changes to a nonzero
value: a create on a reused slot with the same name, a rewrite, a parent-only move, a tombstone of a row that is not
delete-pending and a detach append nothing, and a rename back to an earlier spelling appends a second
association that readers de-duplicate. `TryAppendDelta` writes the whole entry with `Next` set to the current head,
publishes the entry count, then publishes the head with a volatile store, and only then does the writer store the row's
descriptor word. A crash between those steps leaves unreachable entry storage or a stale association, never a descriptor
without an association. When `DeltaEntryCount >= D` a write that needs a new association (a nonempty name that differs from the row's current
one) is refused before anything of it is stored, exactly like a name that does not fit (a write that keeps the row's
spelling or stores no name is not refused): the journal apply stops at that record and grows the block, whose rebuilt base empties
the delta (see Capacity), then applies the record on the replacement.

Invariant: every row whose descriptor holds name `n` other than zero has an association `(r, n)` in name `n`'s base list
or delta chain. An interrupted writer can leave a stale association, never a missing one.

## Name query passes

A query resolves the matching name entries once. An exact, case-sensitive query walks the chain for the pattern and
takes the single ordinal match. An exact, ignore-case query walks that one chain and collects every entry the fold
matches (an inline set of four identifiers, then a rented array); `Find` under ignore case prefers the child spelled
exactly as the segment, else the lowest row.

An exact query then reads no row table pass: it gathers candidate rows from the [posting regions](#posting-regions) and
verifies them. The gather captures the delta count, the posting base counts and the row count once, under the query's
borrow, before it reads anything else. For each matching identifier `n` it appends the base list when `n` is within
the captured base name count, and walks the delta chain from the head `n & (bucket count - 1)`, keeping entries whose
name is `n`, whose index is within the captured delta count and whose row is within the captured row counts of its region. More than
one identifier, or any delta row, sorts and de-duplicates the candidates in a rented `uint[]`; one identifier with no
delta row is already ascending. Each candidate row, in ascending order, is then read once: it is kept only if its
descriptor still holds one of the identifiers (the verified-postings rule) and it passes the column predicates, the
subtree test and, for `Find`, the parent test. A stale association is skipped, and a row that stayed unchanged during the
query is never missed, because its association was published before the query began and the base never changes. A row
renamed or created during the query may or may not appear, as for any query. Results are in ascending row order. There
is no row-scan fallback for an exact query. The one exception is the empty name, identifier zero: the build skips
unnamed rows, so an exact query for `""` reads the descriptors of the captured rows once to collect the in-use rows
that hold it; scans never write an empty name (the MFT root is stored as `.`), so only a journal record with an empty
file name can produce one.

The internal multi-name search (`SearchEngine.SearchExactNames`, `FileIndex.SearchExactNames`) resolves each requested
name, gathers the union of their identifiers once and verifies each candidate row once. Result `i` is for `names[i]`,
equal to the single-name search, in the same row order; identifiers two requests share answer both.

Substring and glob queries first scan the published name entries into a rented `ulong[]` bitset. When the matching
identifiers' base lists plus every captured delta entry come to at most one sixteenth of the captured rows, the bitset
did not match the empty name, and the block's posting base is built, the query gathers and verifies their candidate rows
exactly as an exact query does, testing each candidate's identifier against the bitset. Otherwise it scans rows by
testing the bit for each row's identifier: dense matches verify so many scattered rows that one sequential pass is
faster, and only a row pass finds unnamed rows. The same setup serves materialized search and both enumeration APIs. A
query without a name predicate skips name matching.

Sorting several identifiers' candidates goes through a rented bitmap of the captured rows when there is at least one
candidate per eight bitmap words: each row sets its bit and the bits are read back in order, which sorts and
de-duplicates in time linear in the rows and the candidates, and drops a row at or beyond the captured row count, which
verification would skip. Fewer candidates are sorted by comparison.

Ignore-case matching is defined once: a name matches a pattern exactly when the ordinal match of the fold of the name
against the fold of the pattern succeeds. The pattern is folded and encoded once per query. An ASCII entry uses
byte operations when the folded pattern is ASCII (a pattern whose fold is not ASCII cannot match it, which is decided
in constant time); a UTF-16 entry is folded into a reusable buffer and matched as characters. A case-sensitive query
compares the original pattern ordinally, so a case-sensitive substring is an ordinal search for the original text. A
glob is always wildcard matching (`?` one unit, `*` any run), never reduced to one literal test. `ı` (U+0131) keeps its
own fold because .NET leaves it alone under invariant casing; `ſ` (U+017F) folds to ASCII `S`.

The entry pass captures its count once, so identifiers appended afterwards do not match that pass. Contents are not
frozen: an existing row can change between matching and consumption. Borrow ownership spans both passes.
Cancellation is checked before setup, at least every 4096 name entries, before the first row and at least every 4096
examined rows, including rejected rows: table rows for a substring or glob query that scans, and for an exact query
or a substring or glob query that reads the postings, posting entries (each 4096-entry slice of a base list, and each delta entry visited) and candidate rows verified, the first of
each being a checkpoint. A materialized search above 65,536 candidates verifies partitions of the sorted candidate
array on several threads, in the same cadence, and concatenates them to keep ascending order. Bitsets and candidate
buffers are returned on completion, disposal and failed setup. See
[query lifetime](query-lifetime.md).

## Measuring name storage

`Benchmark.exe index-storage --synthetic 3000000 [--linked-file-share S --extra-names M] [--delivery direct|dump|broker]` measures managed synthetic input generation and the production MFT
row and link writers. The run uses seed 42: random 20-character ASCII names, every tenth record a directory, `.git` and `HEAD`
once per hundred records, root record 5, and optional hard-link slices across base and extension deliveries. These mostly distinct random names give little deduplication benefit;
real-drive name repetition is a different workload.

The reported scan write time separates base slices, accepted-link counting, the single link-region extension, link writes and total managed-writer time; completion and resident posting rebuild remain separate. It excludes block allocation and cleanup. Storage output separates live rows, live files, link rows and link-region bytes, pool usage, occupied name entries (12 bytes per entry, excluding reserved entry zero), page-rounded reserved entry storage, link buckets and posting words. Final and peak file bytes are separate. Peak memory covers a fresh process including input generation and block production, on Windows and Linux only. A single run is a throughput observation, not a statistical performance comparison. The temporary block is deleted after measurement.

The `direct` delivery finalizes links locally. `dump` uses dump validation over the same managed slices. `broker` encodes the production capacity and bounded link-batch frames, decodes them in memory, extends the client block and writes the links through the client sink; it reports frame bytes and throughput. All three are managed-writer measurements, never native volume-parse numbers. Broker delivery uses no named pipe, elevation or live volume. The report derives the deleted one-row-per-five-slots reserve as `ceil(S / 5)`, computes its file length with the current layout formulas, and labels both values derived. With zero links, two independently produced completed blocks are compared byte for byte.

### Separating completion from row consumption

`Benchmark.exe index-pipeline --synthetic 14000000 --distinct-names 1000000 [--linked-file-share S --extra-names M] --iterations 5`
measures a larger, deduplicated block; omit `--distinct-names` for one distinct name per row.
The default iteration count is five. Rows and distinct names are positive, at most 100 million,
and distinct names cannot exceed rows. Names are fixed-length, 13-character ASCII text.
The first vocabulary-sized prefix interns every name, and subsequent rows select names by
`row * 2654435761 % distinctNames`, computed with 64-bit arithmetic; optional link flags add `M` extra names on share `S` of files. This is synthetic input,
not a model of NTFS record gaps, watch churn, name lengths or directory structure.

The runner also produces one exact-sizing storage block and prints the phase, geometry, final/peak byte and derived-reserve report described above. It then warms up one fresh pipeline block and measures each iteration in another fresh, exactly sized block.
`block-completion` times `BlockWriter.Complete`, including posting construction,
the flush and the complete flag. `posting-rebuild` separately times the posting builder over the resident,
completed block. These observations do not isolate flush by subtraction: their page conditions differ.
Input generation, row writing, allocation and disposal are outside both timed intervals.

`rows-metadata`, `rows-names` and `rows-one-per-file` exercise the production row enumerator with a snapshot borrow
and no name predicate (`rows-one-per-file` sets `SearchQuery.OneRowPerFile = true`). All passes warm their pages once before measurement. `rows-metadata` sums
non-directory sizes; `rows-names` and `rows-one-per-file` hash every name character without allocating strings. Checksums
are printed so a faster run cannot silently omit consumption, and each block reports `Time per row` alongside its median.

`rows-paths` uses a separate block with the requested row count: each group of 128 rows has
a twelve-directory spine, leaves under directory depths six through twelve, and a mix of ASCII
and UTF-16 names. It warms up once, then builds `FileEntry.Path` for every row on each pass and
hashes every result character. Generation and completion are not timed. The scenario reports the
median elapsed time and current-thread allocated bytes per pass, including the result strings.
All five scenarios report medians; `--distinct-names` controls only the first four scenarios.

Memory counters cover the **whole pipeline**, including synthetic input generation, warmup and all
iterations, in the current process. They are not isolated per-scenario allocation measurements.
Use a fresh process for each comparison, identical arguments and at least five iterations on the
same quiet machine. Repeat or alternate baseline/candidate runs to assess environmental noise.
Temporary blocks are delete-on-close and the temporary directory is removed after the run.

`Benchmark.exe index-write --synthetic 2000000 --iterations 5 --unique-names 200000 [--linked-file-share S --extra-names M]` isolates transfer with
prebuilt 4096-row entry and link batches and deterministic ASCII spellings. The distinct-name count controls repetition.
After one warmup it reports medians, ranges and time per row for the production MFT transfer, name interning under one scope,
empty-name row writes (including per-row access and publication), access scopes alone, and the UTF-16 append/copy
algorithm. These are independent workloads, not additive sub-step instrumentation. The append comparison is not a
run of the former complete writer. Allocation, native parse, completion and flush are outside the timing windows.
Temporary blocks are deleted after each phase. Memory counters cover the whole benchmark process, including input
generation and all phases; use fresh processes when comparing peak private bytes and working set.

### Measuring watch growth

`Benchmark.exe index-growth --synthetic N [--linked-file-share S --extra-names M] [--iterations K]` measures what a [watch growth](watch-lifetime.md) costs.
It is reported only. It is not in the release comparison set, `compare` does not read it, and it never goes into
`Benchmark/baselines/`. The block is a synthetic MFT block of N base rows (plus optional initial hard-link rows) with the volume plan for N, so `D = max(65536, ceil(S / 8))`. The
root is row 5, and rows 6 onward are files under it. Their 15-character ASCII names are shared in pairs or more:
there are half as many distinct names as file rows, capped at half of `E`. Each phase block reports `Time per row` alongside its median pause:

- `growth-verbatim`: a delta growth of the fresh block, which has no unused names. It runs the copier's phases
  (`NameReferences.Count`, `BlockFile.Create`, `BlockCopier.CopyRows`, `CopyNames`, `CarryHeader`,
  `PostingBuilder.Build`, then the flush) with one clock read between phases. A delta growth keeps `E`, so it
  copies the bucket region. `NamePool.RebuildBuckets`, which a growth that changes `E` runs instead, is timed
  separately on the same replacement and is not in the pause.
- `growth-links`: a `WriteRefusal.Links` growth of the fresh block that doubles `LinkCapacity`, copies link rows and
  link entries alongside record rows, rebuilds link buckets when the link bucket count changes, and builds a fresh
  posting base over record and link rows.
- `growth-compacting`, plus `growth-mix-verbatim` on the same source: the block is first opened cache-only through
  `FileIndex`, and its delta is filled through the journal apply path with the mix measured on a real volume. Half
  the name changes create a file under a new name on a reused headroom record, so about 56 percent of the new names
  end unused (77,452 new and 43,571 unused on the real block). The other half rename a file to a name already
  stored. The phases are then timed with `NameCompaction.CopyNames` and with the verbatim name copy. Each block
  states whether the default plan compacts this growth.
- `growth-burst` (plus `growth-links-burst` when link options are supplied): S creates through the journal apply path (`FileIndex.ApplyJournalEntriesAsync`, the core a pump
  runs), in 4,096-record batches over the slot headroom. Every other create interns a new name. `growth-links-burst` instead
  adds hard links past `LinkCapacity` in 8-record batches, after 64 unmeasured creates: its growth lands in the first link
  batch, so the warm-up keeps the session's first-use cost out of the pause and the small batches leave plain ones to compare
  with. It reports no `Time per row`. The block grows
  each time the delta (or link region) fills. A growth's pause is the time its batch took beyond the
  median batch that did not grow. The growth-step hooks split out the copy (replacement created to copied) and the
  renames and publication. The report lists each growth's diagnostics line, the bytes copied (the used bytes written
  into each replacement: rows, sequence numbers, link rows, link entries, link buckets, entries, pool, buckets and posting base) and the bytes per
  change.

- `growth-first-link`: one hard-link add to a separate zero-link block, forcing capacity from zero to 4,096. It reports copy pause, bytes copied, growth count and the absence of reused slots.
- `growth-link-churn`: 205,000 alternating hard-link adds and removes through the journal apply path on the same zero-link source. It reports total copy pause, bytes copied, growth count and slot reuse. Both phases run even when the main block has initial links, preserving the zero-capacity precondition.

The pause is every phase except the flush, which a watch growth runs on a background task. The flush phase includes the
file commit and the header page; the figures below were measured before the commit was added. Each copy run warms up
once, then reports the median, minimum and maximum of K runs. Each burst run starts from a fresh copy of the block.
Temporary files are deleted.

Measured 2026-11-15 on a 16-core desktop CPU (32 threads) with 64 GB of RAM and a PCIe 4 NVMe SSD, Release build. The
machine was shared with other build and test work, so maxima include interference. Commands:
`Benchmark.exe index-growth --synthetic 955392 --iterations 5` (`S` = 1,194,240, the real volume's slot count) and
`Benchmark.exe index-growth --synthetic 8000000 --iterations 3` (`S` = 10,000,000). Medians, with the range in
parentheses, in milliseconds:

| Phase | 1.2 million slots, verbatim | 1.2 million, compacting (mix) | 10 million, verbatim | 10 million, compacting (mix) |
| --- | --- | --- | --- | --- |
| Reference count | 1.6 (1.5 to 2.9) | 1.7 (1.6 to 1.7) | 11.2 (10.4 to 13.3) | 9.9 (9.6 to 10.3) |
| Create replacement | 0.5 (0.4 to 0.6) | 0.4 (0.4 to 0.4) | 0.9 (0.9 to 1.0) | 1.3 (0.6 to 1.8) |
| Copy rows | 9.9 (9.7 to 13.1) | 9.8 (9.6 to 9.9) | 96 (93 to 106) | 92 (86 to 98) |
| Copy names | 4.8 (4.6 to 7.1) | 38.5 (36.3 to 42.7) | 20.8 (19.0 to 21.1) | 146 (143 to 164) |
| Posting build | 6.0 (4.5 to 6.5) | 4.6 (4.6 to 5.6) | 45 (43 to 48) | 42 (40 to 42) |
| **Pause** | **22.9 (21.2 to 28.7)** | **54.8 (52.7 to 59.9)** | **174 (167 to 190)** | **288 (282 to 316)** |
| Flush (off the pause) | 44 (40 to 57) | 40 (38 to 61) | 533 (93 to 627) | 572 (531 to 905) |
| Bucket rebuild (when `E` changes) | 18.9 (14.4 to 27.9) | none | 98 (55 to 145) | none |
| Used bytes written | 53,210,568 | 55,463,418 | 363,994,341 | 382,859,148 |

The header carry is under 0.01 ms everywhere. On the same mixed source, a verbatim copy pauses for 22.1 ms
(22.0 to 22.4) at 1.2 million slots and 150 ms (145 to 174) at 10 million. At 1.2 million slots the mix leaves
41,990 of 552,334 stored names unused (7.6 percent), which is below one eighth, so the default plan copies verbatim.
At 10 million it leaves 351,597 of 2,425,001 unused (14.5 percent), so the plan compacts. Compacting costs about
twice the verbatim name copy's pause. A second process run at 1.2 million slots gave pauses of 20.4 ms (19.8 to 20.8)
verbatim and 40.9 ms (38.8 to 43.8) compacting, flushes of 106 to 134 ms, and a burst total of 206 ms (146 to 684). At 1.2 million slots, the table's rounded median pause is
23 ms verbatim and 55 ms compacting.

The bursts (5 runs at 1.2 million slots, 3 at 10 million):

| | 1.2 million slots | 10 million slots |
| --- | --- | --- |
| Creates | 1,194,240 | 10,000,000 |
| Growths | 3: delta to 298,560, delta to 597,120 (compacting), delta to 1,194,240 (compacting) | 3: delta to 2,500,000, name entries to 7,200,000 (compacting), delta to 5,000,000 (compacting) |
| Pause per growth | 28.6, 66.8, 62.7 (ranges 26.8 to 85.5, 56.2 to 96.0, 59.6 to 103.0) | 215, 510, 468 (ranges 199 to 229, 413 to 563, 376 to 522) |
| Of which renames and publication | 1.0 to 1.3 each | 1.0 to 1.1 each |
| Total pause | 186 (155 to 240) | 1,153 (1,134 to 1,207) |
| Bytes copied | 193,488,408 | 1,383,871,631 |
| Bytes copied per name change | 162.0 | 138.4 |

No record was skipped. The burst's growths after the first compact, because the reused headroom records leave
their earlier names unused: from 701,614 to 597,118 names and then from 895,678 to 597,118 at 1.2 million slots.
At 10 million slots the second growth is a name-entry refusal. It compacts from 3,600,000 to 2,800,001 names, which
is still more than half of `E`, so `E` doubles. The thresholds stay at their defaults. At the real volume's mix,
unused names stay below one eighth for one delta period, so the first growth copies verbatim at the cheaper pause.
Under sustained churn they pass one eighth by the next growth, so names are shed every other growth or so.

## Walk blocks

A walk producer has no record numbers. Its single writer assigns dense
row numbers as directory results arrive, with root row 0 parenting itself and
every other parent row preceding its children. Row order between directories is
unspecified and can differ between scans. Parent columns retain the same shape
as other blocks. Walk blocks have no journal cursor and their
`IndexRecordKey` reports `ProducerKind.Walk` and sequence number zero. Because traversal order can change between scans, its record number and key hold only within one scan.

A walk writes one row per path. Each hard link of a file gets its own row with the full size, and nothing in the block
says that two rows are one file; an MFT block identifies them by `RecordKey`.

## MFT blocks

Rows are dense by NTFS record number: row i is record i, with unused slots left
empty and the volume root at row 5 (`BlockHeader.RootRow`). `RowCount` is the
highest written slot plus one. `LiveRowCount` counts live names, directories included.
`LiveFileCount` counts a linked file once while any of its names is live. Both exclude tombstones
and delete-pending names. A scan writes `RowFlags.SizeUnknown` alone among the size flags and a zero size
when no usable data size was found in the base record or any in-use extension of the same file
(a named stream, a nonzero lowest VCN, a negative nonresident size or no `$DATA`). A known zero size
means an empty file or a directory. Journal invalidation retains an observed size at offset 16
with both size flags set, as described under [Row](#row).

The record row takes the first non-DOS `$FILE_NAME` in the base record. A base with an
`$ATTRIBUTE_LIST` and no such name takes the first non-DOS name in extension record order.
An extension must be in use and refer to the base's record and sequence number. Selection does
not check the base's individual list entries. Each additional distinct parent and name goes in
the [link region](#link-region). With no eligible name the base gets no row.

The non-elevated client plans capacities from `NtfsVolumeInformation`, creates
the block file and its named section with no link region, and owns the backing file.
The elevated broker opens the older, smaller section and writes record rows and base names directly from parse batches,
without resolving full paths. After the accepted-link preflight and scan-window restoration, the broker sends the final
link capacity and bounded link batches. The client adopts base cursors, extends its own mapping once, writes the links through the production
link sink, builds postings, and completes the block. Populated regions do not move when the file grows,
so the broker's older view remains readable until it is disposed. A crash before completion leaves a block the client discards.

The section header is shared with a less trusted process, so the broker treats it
as input. `NamedBlockSection.OpenExisting` maps the whole section, takes one private
copy of the header and validates it with `BlockHeader.ValidateSection`: magic,
version, row and name-entry counts and name-pool used within their capacities, the
bucket count the formula gives for the entry capacity, and a total block size equal
to the mapped length. A rejected section fails the scan request with an `Error`
frame naming the `BlockValidationResult`. Every `BlockFile` keeps the capacities of
the copy it was built from and derives its region offsets from them; spans and
writer bounds checks never read the mapped header. The writer tracks row count and
name-pool used and name-entry count itself and publishes each change to the header without reading it
back: the creator writes the header's initial capacities once, the client publishes the final link capacity,
and the writers publish their cursors. On `LinkCapacity`, before extending or writing any links, the client adopts the
base-row cursors when the initial capacities equal its own. After the broker reports the scan ready, the client validates the completed header and its final cursors.

Journal mutation coalesces NTFS close records. NTFS ends every open cycle with a record
that repeats the cycle's reasons plus `USN_REASON_CLOSE`, and the watch reads with
`ReturnOnlyOnClose = 0`, so every intermediate record arrives. `JournalMutator` tracks,
per root block, the reasons each row's open cycle already reported; a close record that
adds no new reason refreshes the row's attributes without emitting a
second change, so one real transition raises one change. Writes inside the create cycle (records
whose reasons still include `USN_REASON_FILE_CREATE` before the cycle's close) are part of the
creation and raise no extra changes, so a create-write-close cycle emits only `Created`.
A repeated reason bit is suppressed
only as the echo of what the cycle already applied: a second `USN_REASON_RENAME_NEW_NAME`
inside one open cycle carries a new name or parent and classifies again, because NTFS writes
one old-name/new-name record pair per rename and does not require a close between renames.
The rename echo is therefore keyed on the name and parent the record carries, not on the
reason bit alone. The state is runtime-only - it is not part of this format, is not
persisted, and is discarded with the block a rescan replaces. A sequence-number change on
the row resets the cycle, since the MFT segment was reused by a new file.

The [journal rules for link rows](#journal-rules-for-link-rows) use the exact parent and name
of the affected link. The watch opens no lookup handle.

## Watch catch-up

An MFT-backed `FileIndex` has one watch instance and catch-up state for its root. Each
lifecycle method returns one `RootOperationResult` for the index's root. When
`FileIndex.StartWatchingAsync(cancellationToken)` starts the root's watch, or a rescan restarts
one whose watch is still requested, the root arms from the journal cursor persisted in its
block header (`USN journal identifier` and `USN next USN`). `StartWatchingAsync` returns once
the channel is connected and the start request is written; catch-up is observed separately.

The source captures the journal tip for the arm. Backlog batches between the persisted
cursor and that tip are streamed and applied to the block in place, advancing the header's
`USN next USN` and updating `LiveRowCount`, `LiveFileCount` and file rows under the volume's write gate. A
`VolumeCaughtUp` item transitions `RootWatchStatus.State` from
`WatchState.CatchingUp` to `WatchState.CaughtUp`. Live mutations continue on
the same watch instance.

Catch-up reaches that sampled journal position, not an atomic metadata snapshot of the volume. A file held open by
a writer can change size and last-write time on disk with no further journal record until close, so a caught-up
watched row and a fresh scan can each hold a different known size or time. An applied close invalidates only the
fields affected by new data or basic-information reasons for that open cycle (see [Row](#row)). A watched
directory's last-write time and its known flag stay unchanged when a child is created, renamed or deleted without
a journal record for the parent. Stat the path or rescan after writers close when current metadata is required.

`FileIndex.WaitForCatchUpAsync(cancellationToken)` returns one `RootOperationResult` for the
index's root, following its current watch instance or pending replacement. Its result succeeds
immediately when the root is already caught up, is `Failed` with the root's exception in
`Exception` when the watch failed or its last start was refused, and is `NotApplicable` when the
root's watch is not requested and it has no current watch. Stop or committed replacement retires
a pending watch instance and settles its wait as `Failed` with an `OperationCanceledException`
in `Exception`. A rescan keeps a healthy watch and its waits attached during production and retires
the old watch only when the replacement commits; a wait issued after that commit and before the
replacement registers follows the pending replacement. Failed or cancelled production leaves the
healthy watch and its waits untouched. Caller cancellation cancels the wait task without
stopping the root's watch; index disposal cancels the wait task through the index's disposal
token.

A `Volume` or `Apply` fault moves the root to `WatchState.Recovering` and starts an
automatic rescan. A wait issued during recovery settles as `Failed` with the exception that
ended the prior watch. After recovery starts the replacement watch and the root reads
`CatchingUp`, call `WaitForCatchUpAsync(cancellationToken)` again to follow that instance. If
recovery fails, or the replacement watch faults with a `Volume` or `Apply` fault before reaching
`CaughtUp`, the index raises a `Recovery` fault and leaves the volume `Faulted` until a consumer starts or rescans it. A
`Channel` fault does not recover automatically. A successful manual rescan whose replacement
watch cannot start raises `RescanRestart` and leaves the root `Faulted` without automatic
recovery; the scan returns normally. The fault and `RootWatchStatus.FailureMessage` name the
rescan, and the start failure is the inner exception. Stop returns the fault once as `Failed`.
Across a successful swap, old `Changed` events can arrive after publication and repeat during
the new watch's catch-up; queries can lag until it reports `CaughtUp`.

Calling the wait is optional. The index observes the watch's failure even when no caller waits;
faults still reach `WatchChanged`, `RootWatchStatus.FailureMessage`, and
`RootWatchStatus.State`.

## Sidecars

A follow-up children table is a separate file next to the block. It is never a format change. The per-name
posting index is not a sidecar: it lives in the block (see [Posting regions](#posting-regions)), so one owner lock
covers one crash state. A sidecar is bound to the block file it was built from,
not to `generation`, which restarts when a cache is deleted and its block is recreated.
