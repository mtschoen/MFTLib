namespace MFTLib.Index;

/// <summary>Owns a scan's canonical cache file and its sibling owner lock.</summary>
internal sealed partial class CanonicalCacheSlot(BlockStore store, ResolvedRoot resolved, FileIndexOptions options,
    FileIndex.IndexHooks hooks, string cacheDirectoryPath, Action<string> diagnostics)
{
    // Leaf lock after the scan's lifecycle gate, write gate and StateLock; it guards only the owner handle.
    readonly Lock _ownerLock = new();
    IDisposable? _canonicalLock;

    /// <summary>Why the cache directory could not be created or secured at the last attempt, or null.</summary>
    internal string? DirectoryFailure { get; private set; }

    /// <summary>Why a root that can own a slot does not: its directory, else the slot's owner lock.</summary>
    internal RootFailureKind OwnershipRefusal =>
        DirectoryFailure is null ? RootFailureKind.InUse : RootFailureKind.CacheDirectoryUnusable;

    /// <summary>
    ///     The refusal of the last ownership attempt, as a value the block published without the slot keeps: a later
    ///     attempt overwrites the slot's own record. A root that cannot own a slot at all has no usable cache.
    /// </summary>
    internal FileIndex.SlotRefusal DescribeRefusal() => CanOwnCanonicalSlot
        ? new FileIndex.SlotRefusal(OwnershipRefusal, DirectoryFailure)
        : new FileIndex.SlotRefusal(RootFailureKind.CacheDeclined, DirectoryFailure: null);

    internal enum CanonicalSlotOutcome
    {
        NotOwned,
        Owned,
        Declined
    }

    internal CanonicalSlotOutcome ResolveCanonicalOwnership(bool writes)
    {
        if (!CanOwnCanonicalSlot)
        {
            return CanonicalSlotOutcome.NotOwned;
        }

        if (EnsureCanonicalOwnership())
        {
            return CanonicalSlotOutcome.Owned;
        }

        return !writes ? CanonicalSlotOutcome.Declined : CanonicalSlotOutcome.NotOwned;
    }

    internal bool CanOwnCanonicalSlot => options.CacheMode != CacheMode.Disabled && !resolved.VolumeNotReady;

    internal string CanonicalBlockPath() =>
        Path.Combine(cacheDirectoryPath, BlockFile.BlockFileName(resolved.BlockRoot, resolved.VolumeSerial));

    internal CacheLocation? DescribeCacheLocation(bool ownsCanonicalSlot) =>
        options.CacheMode == CacheMode.Disabled
            ? null
            : ownsCanonicalSlot
                ? CacheLocation.OwnedCanonical
                : CacheLocation.PrivateFallback;

    /// <summary>
    ///     Takes the root's per-block owner lock if this index does not already hold it, and on taking it
    ///     sweeps the stale siblings a killed process can leave, before this index renames or writes
    ///     anything in the slot: at open, and on a rescan that moves a privately scanned root into a slot
    ///     another index has freed. A scan never holds a canonical block without the lock, so nothing the
    ///     sweep finds is a file this scan renamed aside. Called with the lifecycle gate held and neither
    ///     the write gate nor the scan's state lock. The cache directory is created or secured first, and no
    ///     lock is attempted in one that cannot be. False means the lock could not be acquired because of
    ///     contention or an access or I/O failure, of the directory or of the lock file.
    /// </summary>
    internal bool EnsureCanonicalOwnership()
    {
        if (HoldsCanonicalOwnership())
        {
            return true;
        }

        if (!TryPrepareDirectory())
        {
            return false;
        }

        var ownerLock = store.TryAcquireOwner(CanonicalBlockPath());
        if (ownerLock is null)
        {
            return false;
        }

        lock (_ownerLock)
        {
            _canonicalLock = ownerLock;
        }

        CleanupStaleSiblings();
        return true;
    }

    /// <summary>
    ///     Creates or secures the cache directory for an open whose root takes no slot. A failure is only
    ///     reported to diagnostics: the root reads and writes nothing there.
    /// </summary>
    internal void PrepareUnusedDirectory()
    {
        if (options.CacheMode != CacheMode.Disabled)
        {
            TryPrepareDirectory();
        }
    }

    /// <summary>
    ///     Creates the cache directory or re-applies its protection. A block holds whole-volume metadata, so a
    ///     directory that cannot be secured is not used at all.
    /// </summary>
    bool TryPrepareDirectory()
    {
        try
        {
            store.PrepareDirectory(cacheDirectoryPath);
            DirectoryFailure = null;
            return true;
        }
        // Applying the Windows access control list reports a file system that refuses it as
        // InvalidOperationException or NotSupportedException.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or InvalidOperationException or NotSupportedException)
        {
            DirectoryFailure = $"cache directory '{cacheDirectoryPath}' cannot be used ({exception.Message})";
            DiagnosticsReport.Send(diagnostics, $"Root {resolved.Root}: {DirectoryFailure}.");
            return false;
        }
    }

    /// <summary>Whether this index holds the root's owner lock.</summary>
    internal bool HoldsCanonicalOwnership()
    {
        lock (_ownerLock)
        {
            return _canonicalLock is not null;
        }
    }

    /// <summary>
    ///     True when <paramref name="block" /> is the canonical file of a slot this index owns, the license to rename
    ///     it. A private or cache-disabled block grows into a new private delete-on-close file instead.
    /// </summary>
    internal bool OwnsCanonicalFileOf(BlockFile block) =>
        HoldsCanonicalOwnership() && !block.DeletesOnClose &&
        string.Equals(block.Path, CanonicalBlockPath(), StringComparison.Ordinal);

    /// <summary>The caller holds the scan's state lock.</summary>
    internal void ReleaseCanonicalOwnership()
    {
        lock (_ownerLock)
        {
            var owned = _canonicalLock;
            _canonicalLock = null;
            owned?.Dispose();
        }
    }

    IEnumerable<string> ListCacheFiles(string pattern) =>
        hooks.EnumerateCacheFiles?.Invoke(cacheDirectoryPath, pattern) ??
        store.EnumerateEntries(cacheDirectoryPath, pattern).Select(entry => entry.Path);

    /// <summary>
    ///     Deletes the siblings a killed process can leave beside the canonical file: a <c>.retired-*</c> file a
    ///     rescan or a watch growth renamed aside, and a <c>.growing-*</c> replacement a walk or a watch
    ///     growth was still writing. Runs under the owner lock, before this index writes the slot.
    /// </summary>
    void CleanupStaleSiblings()
    {
        var blockFileName = BlockFile.BlockFileName(resolved.BlockRoot, resolved.VolumeSerial);
        try
        {
            foreach (var suffix in (ReadOnlySpan<string>)[".retired-*", ".growing-*"])
            {
                foreach (var path in ListCacheFiles(blockFileName + suffix))
                {
                    TryDeleteBestEffort(path,
                        $"sweeping a stale \"{suffix}\" sibling left by a killed process");
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: an inaccessible cache directory is reported by the warm-start
            // attempt that follows, not here.
        }
    }

    /// <summary>
    ///     Where one root's scan writes. <see cref="ScanBlockTarget.OwnsCanonicalSlot" /> is
    ///     the license every rename or delete of the canonical file checks: without it the
    ///     canonical file is not owned by this index and is never validated, renamed, or
    ///     deleted, and the scan goes to a private delete-on-close temp file instead.
    /// </summary>
    internal readonly record struct ScanBlockTarget(string Path, bool DeleteOnClose, bool OwnsCanonicalSlot,
        bool ExistedBeforeScan = false);

    /// <summary>A canonical cache file renamed aside so a scan can write the root's new block in its place.</summary>
    internal readonly record struct RetiredCanonicalFile(string RetiredPath, string CanonicalPath, RootBlock Superseded);

    internal ScanBlockTarget ComputeScanTarget(bool ownsCanonicalSlot)
    {
        if (options.CacheMode == CacheMode.Disabled)
        {
            return new ScanBlockTarget(Path.Combine(Path.GetTempPath(),
                $"mftlib-cache-disabled-{Guid.NewGuid():N}-{BlockFile.BlockFileName(resolved.BlockRoot, resolved.VolumeSerial)}"),
                DeleteOnClose: true, OwnsCanonicalSlot: false);
        }

        if (ownsCanonicalSlot)
        {
            var canonicalPath = CanonicalBlockPath();
            return new ScanBlockTarget(canonicalPath, DeleteOnClose: false, OwnsCanonicalSlot: true,
                ExistedBeforeScan: store.Exists(canonicalPath));
        }

        return new ScanBlockTarget(Path.Combine(Path.GetTempPath(),
            $"mftlib-private-{Guid.NewGuid():N}-{BlockFile.BlockFileName(resolved.BlockRoot, resolved.VolumeSerial)}"),
            DeleteOnClose: true, OwnsCanonicalSlot: false);
    }

    /// <summary>
    ///     Renames the file at <paramref name="target" />'s canonical path aside, when the scan
    ///     writes there, <paramref name="superseded" /> is the block that file backs, and a file
    ///     exists, and schedules it for deletion once <paramref name="superseded" /> is fully
    ///     released. Null when nothing was renamed.
    /// </summary>
    internal RetiredCanonicalFile? RenameAsideForRescan(ScanBlockTarget target, RootBlock? superseded)
    {
        if (superseded is null || !target.OwnsCanonicalSlot || !store.Exists(target.Path))
        {
            return null;
        }

        var retiredPath = $"{target.Path}.retired-{Guid.NewGuid():N}";
        store.Move(target.Path, retiredPath);
        superseded.ReleaseState.ScheduleDeleteAt(retiredPath, diagnostics);
        return new RetiredCanonicalFile(retiredPath, target.Path, superseded);
    }

    /// <summary>
    ///     Cleans up after production into <paramref name="target" /> ended without a block (failed
    ///     or cancelled). A renamed-aside file is restored, which also deletes the partial
    ///     replacement. With nothing renamed, a canonical target's file is deleted here, while
    ///     this index still holds the slot's owner lock; a private target deletes itself on close.
    ///     A file that sat in the slot before the scan (a complete block whose checkpoint the journal
    ///     no longer holds) is judged by what is there now, not by who wrote it: it stays only while
    ///     it is still a complete, valid block, and a truncated or half-written replacement goes.
    /// </summary>
    internal void DiscardUnproducedTarget(ScanBlockTarget target, RetiredCanonicalFile? retired)
    {
        if (retired is not null)
        {
            RestoreRetiredFile(retired);
        }
        else if (target.OwnsCanonicalSlot &&
                 !(target.ExistedBeforeScan && HoldsCompleteBlock(target.Path)))
        {
            DeletePartialCanonicalBlock(target.Path);
        }
    }

    /// <summary>
    ///     True when the file at <paramref name="path" /> still opens as a complete block for the
    ///     volume, the same validation the open path applies before it adopts a cached block.
    /// </summary>
    bool HoldsCompleteBlock(string path)
    {
        // Open reports an unreadable or invalid file as null rather than throwing.
        using var block = BlockFile.OpenCanonical(store, path, resolved.VolumeSerial, out _);
        return block is not null;
    }

    /// <summary>
    ///     Deletes the partial block a failed or cancelled scan left at the canonical path and reports
    ///     the delete, or the failure to delete, through <see cref="FileIndexOptions.Diagnostics" />.
    ///     A failure here never replaces the scan's own exception: the next open rejects whatever
    ///     is left as incomplete.
    /// </summary>
    void DeletePartialCanonicalBlock(string path)
    {
        string report;
        try
        {
            var existed = store.Exists(path);
            store.Delete(path);
            if (!existed)
            {
                return;
            }

            report =
                $"Deleted block file '{path}': removing the partial block a failed or cancelled scan left in the canonical cache slot.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            report =
                $"Could not delete block file '{path}': the partial block a failed or cancelled scan left in the canonical cache slot ({exception.Message}).";
        }

        DiagnosticsReport.Send(diagnostics, report);
    }

    /// <summary>
    ///     Undoes <see cref="RenameAsideForRescan" /> when the scan fails or is cancelled. Nothing to
    ///     do when nothing was renamed.
    /// </summary>
    internal void RestoreRetiredFile(RetiredCanonicalFile? retired)
    {
        if (retired is not { } renamed)
        {
            return;
        }

        var (retiredPath, canonicalPath, superseded) = renamed;
        var step = $"checking the renamed-aside file '{retiredPath}'";
        try
        {
            // A throwing probe rather than Exists: if the cache directory or retired file became
            // inaccessible or disappeared, we must enter the catch instead of deleting the canonical slot
            // or silently clearing the scheduled delete.
            store.RequireExists(retiredPath);
            if (store.Exists(canonicalPath))
            {
                step = $"deleting the partial replacement at '{canonicalPath}'";
                store.Delete(canonicalPath);
                DiagnosticsReport.Send(diagnostics,
                    $"Deleted block file '{canonicalPath}': removing the partial replacement a failed or cancelled scan left before restoring the renamed-aside cache file.");
            }

            step = $"moving '{retiredPath}' back to '{canonicalPath}'";
            store.Move(retiredPath, canonicalPath);

            // The file is back under its own name, which the superseded block's release must not delete.
            superseded.ReleaseState.ClearScheduledDelete(retiredPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The superseded block stays published and mapped from the retired file, so its scheduled delete
            // stays: the retired file keeps an owner and its release attempts deletion. Clearing it would
            // leave the retired file unscheduled on release.
            DiagnosticsReport.Send(diagnostics,
                $"Could not restore block file '{canonicalPath}': {step} failed after a failed or cancelled scan, so the renamed-aside file '{retiredPath}' stays scheduled for deletion when its block is released ({exception.Message}).");
        }
    }

    internal void TryDeleteBestEffort(string path, string reason)
    {
        try
        {
            store.Delete(path);
            DiagnosticsReport.Send(diagnostics, $"Deleted block file '{path}': {reason}.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Whatever still needs this file surfaces its own error; a leftover here is either
            // rejected again next time or, for a leftover still in use, simply left alone.
        }
    }
}
