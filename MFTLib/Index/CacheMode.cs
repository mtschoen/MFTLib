namespace MFTLib.Index;

/// <summary>
///     How <see cref="FileIndex.OpenAsync" /> uses the block cache, as <see cref="FileIndexOptions.CacheMode" />.
/// </summary>
public enum CacheMode
{
    /// <summary>
    ///     Warm-starts each root from the cache directory, scans what is missing and writes blocks
    ///     back. Requires <see cref="FileIndexOptions.CacheDirectory" />.
    /// </summary>
    Persistent,

    /// <summary>
    ///     Opens each root from its existing cache block only and never scans. A root with no
    ///     usable cache (missing, corrupt, or incompatible) is reported as <see cref="RootState.Failed" />
    ///     with <see cref="RootFailureKind.CacheDeclined" />, <see cref="RootFailureKind.CacheIdentityMismatch" />
    ///     (or <see cref="RootFailureKind.InUse" /> when the cache block's owner lock cannot be acquired, and
    ///     <see cref="RootFailureKind.CacheDirectoryUnusable" /> when the cache directory cannot be used)
    ///     instead of falling back to a scan, and <see cref="FileIndex.RescanAsync" />
    ///     remains available to scan it later. Having no scan to replace it with, this open never
    ///     deletes a rejected cache block: the file stays in place for a writing open to rebuild.
    ///     A cache block whose journal checkpoint the journal no longer holds is different: this
    ///     open never watches, and the block is still a correct snapshot as of its age, so it is
    ///     adopted instead of declined, with <see cref="RootWatchStatus.CheckpointLoss" /> set to say
    ///     why the checkpoint could not be resumed. A later
    ///     <see cref="FileIndex.StartWatchingAsync" /> for such a root returns a failed result carrying
    ///     <see cref="JournalCheckpointUnresumableException" /> (see <see cref="RootWatchStatus.FailureMessage" />) and retains
    ///     the watch request (<see cref="RootWatchStatus.IsRequested" />) until a stop withdraws it or a successful
    ///     <see cref="FileIndex.RescanAsync" /> gives the root a fresh cursor and starts the watch.
    ///     Requires <see cref="FileIndexOptions.CacheDirectory" />.
    /// </summary>
    ExistingOnly,

    /// <summary>
    ///     Reads and writes no cache directory. Each block is created in the temp directory and
    ///     removed when the last handle closes: Windows does this with
    ///     <see cref="FileOptions.DeleteOnClose" />, and other platforms unlink the file right after
    ///     creating it. After that unlink, a process killed rather than disposed gracefully leaves no
    ///     stale file behind; a kill during creation before the unlink can still leave one. No cache
    ///     directory is required, resolved or created, even if one is supplied.
    /// </summary>
    Disabled
}
