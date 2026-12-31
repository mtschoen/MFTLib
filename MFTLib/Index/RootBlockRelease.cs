namespace MFTLib.Index;

/// <summary>
///     Owns one mapped block's release and readers independently of the
///     <see cref="BlockMapping" /> object's lifetime, so scan teardown can release a retired block
///     after garbage collection but before its finalizer runs. Released once: by the
///     <see cref="BlockMapping" /> finalizer when the last reader of a retired mapping or the last handle on
///     a retired block becomes unreachable, or by index disposal, which drains borrows first. A released
///     block rejects subsequent handle reads.
/// </summary>
sealed class RootBlockRelease
{
    readonly BlockFile _block;

    /// <summary>
    ///     Completes once the release that started has unmapped the block. Continuations run
    ///     asynchronously so a waiter's remaining work never resumes on the finalizer thread that
    ///     completed this.
    /// </summary>
    readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    ///     Guards <see cref="_borrowCount" />, <see cref="_borrowsDrained" />, the scheduled
    ///     delete and <see cref="_reportedBytes" />.
    /// </summary>
    readonly Lock _gate = new();

    int _releaseState;

    int _borrowCount;

    /// <summary>
    ///     Created by the first asynchronous drain wait that finds borrows outstanding, and
    ///     completed when the last of them is returned. Null while nothing is waiting, so a
    ///     block that is never released asynchronously never allocates one.
    /// </summary>
    TaskCompletionSource? _borrowsDrained;

    List<(string Path, Action<string>? Diagnostics)>? _scheduledDeletes;

    /// <summary>What the garbage collector was told this mapping holds, for its release to take back; zero when nothing was reported.</summary>
    long _reportedBytes;

    internal ReleaseHooks Hooks { get; }

    /// <summary>What releasing gives back in address space and, for a block with a file of its own, on disk.</summary>
    internal long MappedBytes => _block.Length;

    /// <summary>Per-instance test hooks for this release state.</summary>
    internal sealed class ReleaseHooks(RootBlockRelease owner)
    {
        /// <summary>Invoked after borrows drain, before the block is unmapped, outside <see cref="_gate" />.</summary>
        internal Action? _releaseStarted;

        /// <summary>Invoked by <see cref="FileEntry.Children" /> once its borrow is counted, before it reads a row.</summary>
        internal Action? _readerAdmitted;

        internal Action<long> _addMemoryPressure = GC.AddMemoryPressure;
        internal Action<long> _removeMemoryPressure = GC.RemoveMemoryPressure;

        /// <summary>How many readers are holding this block open right now, read under the owner's gate.</summary>
        internal int OutstandingBorrowCount
        {
            get
            {
                lock (owner._gate)
                {
                    return owner._borrowCount;
                }
            }
        }
    }

    internal RootBlockRelease(BlockFile block)
    {
        _block = block;
        Hooks = new ReleaseHooks(this);
    }

    /// <summary>
    ///     True from the moment a release begins, before the block is unmapped, so a reader is
    ///     turned away rather than racing the unmap. Deliberately started rather than finished: a
    ///     reader must be refused for the whole of the release, while a caller that wants the
    ///     block actually closed asks <see cref="IsReleaseComplete" /> instead.
    /// </summary>
    internal bool IsReleaseStarted => Volatile.Read(ref _releaseState) != 0;

    /// <summary>
    ///     True once the release has unmapped the block. This, not <see cref="IsReleaseStarted" />,
    ///     is what says the block is no longer held: between the two, the mapping and its file are
    ///     still open.
    /// </summary>
    internal bool IsReleaseComplete => _completed.Task.IsCompleted;

    /// <summary>
    ///     Schedules a renamed-aside path for deletion on release. The block's own
    ///     <see cref="BlockFile.Path" /> never changes when an external operation renames its file,
    ///     and a failed restore followed by growth can leave more than one retired sibling owned.
    /// </summary>
    internal void ScheduleDeleteAt(string path, Action<string>? diagnostics = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        lock (_gate)
        {
            (_scheduledDeletes ??= []).Add((path, diagnostics));
        }
    }

    /// <summary>Cancels the schedule for a file successfully moved back to its canonical name.</summary>
    internal void ClearScheduledDelete(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        lock (_gate)
        {
            _scheduledDeletes?.RemoveAll(scheduled => string.Equals(scheduled.Path, path, StringComparison.Ordinal));
        }
    }

    /// <summary>
    ///     Tells the garbage collector how much a retired mapping holds, once, until <see cref="CompleteRelease" /> takes it back. The
    ///     bytes are added outside <see cref="_gate" />, because adding them can start a collection whose finalizer
    ///     releases this very mapping; a release that began meanwhile found nothing to take back, so it is done here.
    /// </summary>
    internal void AddMemoryPressure()
    {
        Hooks._addMemoryPressure(MappedBytes);
        lock (_gate)
        {
            if (!IsReleaseStarted)
            {
                _reportedBytes = MappedBytes;
                return;
            }
        }

        Hooks._removeMemoryPressure(MappedBytes);
    }

    /// <summary>Takes back what was reported. Called once, by the one <see cref="CompleteRelease" /> of this mapping.</summary>
    void RemoveMemoryPressure()
    {
        long reported;
        lock (_gate)
        {
            reported = _reportedBytes;
        }

        if (reported != 0)
        {
            Hooks._removeMemoryPressure(reported);
        }
    }

    /// <summary>
    ///     Records one reader, or reports that a release has begun and the block is on its way
    ///     out. Taken under the gate rather than through an interlocked increment so a borrow can
    ///     never be admitted after the release flag is read but before the count moves.
    /// </summary>
    internal bool TryTakeBorrow()
    {
        lock (_gate)
        {
            if (IsReleaseStarted)
            {
                return false;
            }

            _borrowCount++;
            return true;
        }
    }

    /// <summary>
    ///     Gives one reader's claim back, waking whichever release path is waiting for the last
    ///     of them.
    /// </summary>
    internal void ReturnBorrow()
    {
        lock (_gate)
        {
            _borrowCount--;
            if (_borrowCount > 0)
            {
                return;
            }

            _borrowsDrained?.TrySetResult();
        }
    }

    /// <summary>
    ///     Unmaps the block, or reports that another caller already began. Never waits, for
    ///     either a competing release or an outstanding borrow: the <see cref="BlockMapping" />
    ///     finalizer calls this, and a finalizer thread parked behind another thread stalls
    ///     finalization for the whole process. Waiting for borrows here would also be waiting for
    ///     nothing, because a borrow holds the <see cref="BlockMapping" /> itself and a borrowed
    ///     block is never collected.
    /// </summary>
    internal bool ReleaseUnborrowed()
    {
        if (!TryBeginRelease())
        {
            return false;
        }

        CompleteRelease();
        return true;
    }

    /// <summary>
    ///     Claims the release for this caller, which also closes the door on new borrows. The
    ///     block stays mapped until <see cref="CompleteRelease" /> runs, so a deterministic
    ///     caller can drain the readers that are already inside in between.
    /// </summary>
    bool TryBeginRelease()
    {
        lock (_gate)
        {
            // Under the gate so the flag a borrow reads and the flag a release sets are the same
            // decision: a borrow admitted just before this point is counted and waited for, and
            // one that arrives just after is refused.
            return Interlocked.Exchange(ref _releaseState, 1) == 0;
        }
    }

    void CompleteRelease()
    {
        try
        {
            Hooks._releaseStarted?.Invoke();
            Unmap();
        }
        finally
        {
            // Completed in a finally rather than after the unmap. A waiter parked forever on a
            // completion that never arrives would be a new failure on top of a failed release.
            // The exception still reaches this call's own caller.
            RemoveMemoryPressure();
            _completed.TrySetResult();
        }
    }

    void Unmap()
    {
        (string Path, Action<string>? Diagnostics)[] scheduledDeletes;
        lock (_gate)
        {
            scheduledDeletes = _scheduledDeletes?.ToArray() ?? [];
        }

        if (scheduledDeletes.Length != 0)
        {
            // Its file goes next, so writing its dirty pages out first would only hold up the finalizer thread.
            _block.DeletesOnClose = true;
        }

        try
        {
            _block.TryCloseCleanly();
        }
        finally
        {
            _block.Dispose();
        }
        foreach (var (path, diagnostics) in scheduledDeletes)
        {
            try
            {
                _block.Store.Delete(path);
                DiagnosticsReport.Send(diagnostics,
                    $"Deleted block file '{path}': renamed-aside block file removed after its block was released.");
            }
            catch (IOException)
            {
                // The block file is already unreferenced. A sharing violation or missing path here
                // leaves at most a stale sibling that the next owner's sweep discards, so it must
                // not fail the operation or disposal that triggered the release.
            }
            catch (UnauthorizedAccessException)
            {
                // Same reasoning as the IOException case above: a permission error on a file
                // nothing references any more must not fail the release that triggered it.
            }
        }
    }

    /// <summary>
    ///     Releases, or waits out the release another caller already started, without blocking a
    ///     thread. Index disposal uses this, so it returns only once the block is actually
    ///     unmapped rather than once someone else has merely begun unmapping it, and only once
    ///     every reader that was inside the block has left it. Returns whether this call did the
    ///     releasing.
    /// </summary>
    internal async ValueTask<bool> DrainAndReleaseAsync()
    {
        if (!TryBeginRelease())
        {
            await _completed.Task.ConfigureAwait(false);
            return false;
        }

        await WaitForBorrowsToDrainAsync().ConfigureAwait(false);
        CompleteRelease();
        return true;
    }

    /// <summary>
    ///     Waits for the last borrow taken before the release began to come back, without holding
    ///     a thread while it does. Called only after <see cref="TryBeginRelease" /> has succeeded,
    ///     so the count only falls from here. The completion source is created here rather than up
    ///     front, so a block released with no reader inside it allocates nothing.
    /// </summary>
    Task WaitForBorrowsToDrainAsync()
    {
        lock (_gate)
        {
            if (_borrowCount == 0)
            {
                return Task.CompletedTask;
            }

            _borrowsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _borrowsDrained.Task;
        }
    }
}
