# Block ownership

## Preparing the cache directory

`CacheMode.Persistent` (the default for a non-dump source) and `ExistingOnly`
require a nonblank `FileIndexOptions.CacheDirectory` and a non-null `FileIndexOptions.Root`.
Missing configuration throws `ArgumentException` before directory creation.
`CacheMode.Disabled` needs no directory and ignores a supplied path without
resolving or creating it. Dump sources validate first and supply their own volume:
`Root`, `CacheMode` and `CacheDirectory`
must be null, and `CacheTag` must be default. Other values throw
`ArgumentException` naming the option, including every non-null cache mode.
A dump is never cached.

The application chooses a nonblank, application-owned
`FileIndexOptions.CacheDirectory`. `CacheDirectory.EnsureCreated(path)` returns
a `DirectoryInfo`, creating the directory with protection already in place or
reapplying that protection if it exists. On Windows the current user and SYSTEM
receive full control and inherited access-control entries are blocked. On Unix
the directory has owner read/write/execute permissions (`0700`). This protects
the directory; it is not a recursive repair of every existing file's permissions.

Cached `FileIndex.OpenAsync` resolves the full path once and applies the same protection automatically before
a root's owner lock is taken, and for a root that settles offline or MFT-unavailable without one. A directory
that cannot be created or secured (a file in the way, access refused, a missing drive, read-only media, a path too
long for the file system, protection that cannot be applied) does not fail the open: no lock is attempted and
nothing in the directory is read or written. A `Persistent` open scans into a private block
(`CacheLocation.PrivateFallback`), an `ExistingOnly` open reports `RootFailureKind.CacheDirectoryUnusable` with
the reason in its message, including a cache-only view that joined a `Persistent` open's settle or opened
after it, and `Diagnostics` receives one line. A rescan tries the directory again: it writes the canonical slot
when the directory is usable by then, and a private block when it is not. A string too long to be made into a full path
is an invalid option (`ArgumentException`). `CacheDirectory.EnsureCreated` itself throws what creating or securing
the directory raised: `IOException`, `UnauthorizedAccessException`, `InvalidOperationException` or
`NotSupportedException`.
An application preparing the directory or writing its own sidecar before
an index open should call it explicitly first. For example, file-wizard's
`FileWizard/ContentHashSidecar.cs` calls it before using `content-hashes` inside
the index-cache directory. `CacheMode.Disabled` opens do not create a cache directory.
Dump sources require null `CacheMode` and `CacheDirectory` and default `CacheTag`. Directory preparation takes no block-slot
ownership; block operations still follow the locks described below.

## Block store

Every cache operation on a block goes through one internal `BlockStore`: preparing the directory, existence and length
checks, create and open (which return the mapping the block keeps its pointer from), rename, delete, listing, owner
locks and the stored-key read. The store is consulted once per scan, publication, growth or cache command, never per
row or per access. Production uses `FileBlockStore`, which is the file-system code these contracts describe. The
internal `FileIndexOptions.BlockStore` selects `MemoryBlockStore` for tests: blocks live in unnamed shared-memory
sections, a name holds one reference to its section as a directory entry holds a file, a rename refuses an existing
destination, an owner lock is a name that persists after release, and nothing is flushed. Ownership, warm-start,
publication, growth, and cache inspection/deletion contracts hold over either store; cross-process contention,
access-control failures, crash residue, missing-directory deletion errors, and filesystem path semantics (such as
malformed path validation) are file-store-only and need real files.
Broker sections are file-backed named sections and refuse the memory store. Tests reach the memory store through the
public `MFTLibTestExtensions.MemoryCacheDirectory` ([ruling](api-decisions.md#a-test-selects-the-memory-block-store-through-memorycachedirectory)):
the constructor requires a clock for block last-write timestamps (tests pass a `FakeTimeProvider`), and
`Apply` sets the internal option and a unique cache directory name that never exists on disk. The public
`CacheDirectory` commands always use the file store, so production code that calls them still needs a real directory
in its tests.

- Index contracts:
    - **Block ownership**: a scan's `CanonicalCacheSlot` holds one sibling `<block>.lock` (opened with
      `FileShare.None`, an exclusive non-blocking `flock` on Unix) for as long as it owns a canonical
      cache block, and that lock is taken before any validation, sibling sweep, rename, or
      delete. The sweep, run once when the scan takes the lock, deletes the `<block>.retired-*` files a rescan or a
      watch growth renamed aside and the `<block>.growing-*` replacements a walk growth or a watch growth was
      still writing, all of which a killed process can leave behind. The scan takes the lock at open, or on a rescan
      of a root it scanned privately once the slot is free; that rescan sweeps before it renames the slot's file
      aside, so its own renamed-aside file is never swept. A scan that already holds the lock never sweeps again. Views of the same process share key attach to that scan and lock. A different share key or process that cannot take the
      lock reports the root `Failed` with `RootFailureKind.InUse` on a cache-only open; a non-cache-only
      open instead scans into a private `mftlib-private-*` delete-on-close block and leaves the canonical
      cache untouched. `.lock` files are deliberately never unlinked (unlinking races a fresh
      create-and-lock), so cache-pruning tooling must leave `*.mlix.lock` alone. `FileIndexOptions.Diagnostics`
      receives one line with the path and reason for each block file the index deletes
      explicitly, except that a walk growth reports the superseded file only through its single
      "Grew block file" line and a discarded replacement not at all; null by default (the internal block
      creation options forward it). Sharing is decided at root resolution: volume roots and directory
      views that resolve to the same MFT-eligible volume (not a dump, and no resolution fact such as platform, drive
      type, file system or readiness ruling the MFT out) share one scan when they also reuse the same source
      instance, serial, normalized cache directory (none under `CacheMode.Disabled`) and CacheTag. Walk-only roots,
      dump sources and roots whose resolution rules the MFT out never share. A null source is a key value too and
      does not rule the MFT out at resolution: such opens still register and share one scan, and an open that needs
      production then reports `NoMftSource` (a failure under `MftOnly`).
      The registry retains a closing scan's Closed task until canonical ownership is released, so a racing reopen waits
      rather than taking a private fallback. A view's disposal leaves the mapping and owner lock live for other views.
      `CacheMode.Disabled` and private fallback blocks are created delete-on-close, and their
      removal produces no `Diagnostics` line. Windows removes the file when the last handle closes.
      Elsewhere the runtime only unlinks at handle release, which a kill never reaches, so the
      block is unlinked right after it is created and mapped and its open descriptor keeps the data
      alive. After that unlink, a killed process leaves no block file behind; a kill during
      creation before the unlink can still leave one. A delete-on-close
      block therefore has no path to rename: walk growth and watch growth create the
      replacement of such a block at a fresh private path and never move it into the old one.
      The operating system likewise
      releases the owner lock when its process dies, so a killed index never strands its slot.
      `CacheDirectory.DeleteCached(cacheDirectoryPath,
      roots = null)` is the lock-safe way for a consumer to clear cache blocks: it takes each
      candidate block's owner lock non-blockingly and deletes only while holding it, the same rule `FileIndex`
      itself follows, so it never deletes, renames, or unlinks a block a live `FileIndex` still owns. A block
      that can be identified and whose slot lock cannot be taken, because another owner holds it or the lock file
      cannot be opened or created, reports `CachedBlockDeletionOutcome.InUse` and is left untouched; a delete that
      throws `IOException` or `UnauthorizedAccessException` after the lock is taken reports `Failed` with the
      exception message, and neither outcome stops the remaining candidates. `.lock` files are never deleted by this path either, for the
      same create-and-lock race reason as above. Each returned `CachedBlockDeletionResult` contains `File` (the
      `CachedBlockFile` inventory entry), `Outcome` (the `CachedBlockDeletionOutcome`), and a `FailureMessage` that is
      non-null only for `Failed`. `Deleted` means `File.Delete` completed without error, including when only the block
      file is already absent from an existing directory, an idempotent success rather than a `Failed`; a delete
      whose cache directory is itself gone throws and reports `Failed`. An unselected hashed name whose key can
      no longer be read is omitted before any delete runs and has no result. Consumers render or log the returned results after the call returns. `CacheDirectory.InspectCached(cacheDirectoryPath,
      roots = null, rejectedFile = null)` is one public method with optional root selection
      and an optional `Action<CachedBlockRejection>? rejectedFile` callback carrying a full `Path` and
      human-readable `Message`. Omitting the callback silently excludes rejected names. `DeleteCached`
      keeps an internal overload accepting `Action<CachedBlockRejection>? rejectedFile`;
      rejected-name reporting is not part of its public API. Canonical result lists contain only filenames the
      library recognizes. A malformed `*.mlix` file name ("Invalid block filename.")
      is reported synchronously during eager enumeration, before root filtering and any inspection/deletion
      lock, including for empty selections; callback exceptions propagate before canonical work, and such a
      file is never opened, locked, or deleted. A hashed directory-shaped name that no selected root claims is
      identified later, and only in an unfiltered call (`roots: null`): a call with an explicit root selection
      skips a hashed name that matches no selected root before its lock or key is touched. For such a hashed
      name the unfiltered call attempts the slot lock and then reads its stored key, and only when that key cannot be
      read or does not derive the file name does it report "Unreadable block root key." and leave the file untouched.
      Such a candidate is omitted from both the inspection and the deletion results, whether or not the slot lock was
      acquired. Consumers can collect these reports to
      preserve their own corruption diagnostics without globbing the cache directory themselves.
      A scan into the canonical slot that fails or is cancelled without producing a block deletes its
       partial file through `CanonicalCacheSlot` while it still holds the owner lock, and logs the delete (or the
      failure to delete) through `Diagnostics`; a throwing callback never replaces the scan's own exception.
      A file that already sat in the slot before the scan, such as a complete block rejected only for an
      unresumable checkpoint, is judged by what is there after the failure: it stays only while it still
      opens as a complete, valid block, and a truncated or half-written replacement is deleted. A rescan
      restores its renamed-aside previous block instead; a throwing callback there neither replaces the scan's
      exception nor stops the previous block from returning to the canonical slot. When the restore itself fails
      (checking the renamed-aside file, deleting the partial replacement or moving the file back), `Diagnostics`
      receives one `Could not restore block file` line naming the step and the exception message, and the
      renamed-aside file stays scheduled for deletion on the superseded block: that block stays published and
      mapped from it, so the file keeps an owner, release attempts deletion on a best-effort basis, and the
      renamed-aside file is not reused as the canonical cache. If later watch growth can rename the partial canonical
      file aside, growth copies from the live mapping and publishes a complete canonical replacement; release then
      attempts deletion of both retired siblings independently. A missing canonical file or a refused growth rename
      keeps the existing growth I/O failure behavior, and a refused release-time delete leaves that sibling for the
      next owner's sweep. Whether the next open scans still depends on its
      `CacheMode` (`ExistingOnly` declines without scanning) and whether the canonical slot can be written.
       `RootBlockStatus.CacheLocation` reports the shared block's backing on every view, read from the published-block facts its `ScanBlock` holds. `CanonicalCacheSlot` holds the canonical lock; `CacheLocation` describes the published block:
      `CacheLocation.OwnedCanonical` for the canonical slot held by this index,
      `PrivateFallback` for a private fallback block, and null for
      a `CacheMode.Disabled` block (a blockless root has no `Block` at all). It is independent of
      `BlockOrigin`: both canonical and private scans report `ProducedByScan`.
      The status is captured under the state lock; reread `FileIndex.Status` after
      a rescan. Taking a lock for an in-flight rescan does not change the old
      private block's status; only publishing the replacement does. A failed or
      cancelled scan that leaves the old block in place leaves its backing status
      in place too. The value identifies no process and does not promise that a
      private block's slot is still held elsewhere.
