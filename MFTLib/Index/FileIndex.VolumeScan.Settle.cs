namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        // I11 Settles: one run at a time, selected under StateLock. Writes is frozen after
        // taking LifecycleGate, so joined cache-only readers never change an active production.
        SettleRun? _settle;

        sealed class SettleRun
        {
            internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<bool> WarmVerdict { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Writes { get; set; }
            internal bool RequestedWrites { get; set; }
            internal bool ModeSelected { get; set; }
            internal RootFailureKind Decline { get; set; } = RootFailureKind.CacheDeclined;
            internal string? DeclineDirectoryFailure { get; set; }
        }

        internal async Task<MftUnavailableReason?> SettleViewAsync(IndexView view, CancellationToken cancellationToken)
        {
            await AttachToCurrentBlockAsync(view, cancellationToken).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, view.DisposalToken);
            while (true)
            {
                SettleRun run;
                SettleRun? started = null;
                lock (StateLock)
                {
                    if (Block is not null && _settle is null)
                    {
                        DeclinePrivateFallbackLocked(view);
                        return null;
                    }
                    if (Block is null && _runningRescan is not null && view.Options.CacheMode == CacheMode.ExistingOnly)
                    {
                        RecordViewDeclineLocked(view, RootFailureKind.CacheDeclined);
                        return null;
                    }
                    if (_settle is null)
                    {
                        started = new SettleRun();
                        _settle = started;
                    }
                    run = _settle;
                    if (!run.ModeSelected && view.Options.CacheMode != CacheMode.ExistingOnly)
                    {
                        run.RequestedWrites = true;
                    }
                }
                if (started is not null)
                {
                    _ = RunSettleAsync(started);
                }

                if (view.Options.CacheMode == CacheMode.ExistingOnly)
                {
                    var warm = await run.WarmVerdict.Task.WaitAsync(wait.Token).ConfigureAwait(false);
                    if (!run.Writes)
                    {
                        await run.Completion.Task.WaitAsync(wait.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        lock (StateLock)
                        {
                            if (!warm)
                            {
                                RecordViewDeclineLocked(view, run.Decline, run.DeclineDirectoryFailure);
                            }
                            else
                            {
                                // A run that found a rescan's block already published counts it warm.
                                DeclinePrivateFallbackLocked(view);
                            }
                        }
                    }
                    return null;
                }

                await run.Completion.Task.WaitAsync(wait.Token).ConfigureAwait(false);
                lock (StateLock)
                {
                    if (view.Options.Producer == ProducerSelection.Automatic && Block is null &&
                        _scanFailure is { Failure.Kind: RootFailureKind.MftUnavailable } unavailable)
                    {
                        return unavailable.MftUnavailable;
                    }
                    if (run.Writes || Block is not null || BlocklessState == RootState.Offline)
                    {
                        return null;
                    }
                }
            }
        }

        async Task RunSettleAsync(SettleRun run)
        {
            try
            {
                await PreviousClosed.WaitAsync(ClosingToken).ConfigureAwait(false);
                await LifecycleGate.WaitAsync(ClosingToken).ConfigureAwait(false);
                try
                {
                    bool needsSettle;
                    lock (StateLock)
                    {
                        run.Writes = run.RequestedWrites;
                        run.ModeSelected = true;
                        needsSettle = Block is null;
                    }
                    if (needsSettle)
                    {
                        await SettleAsync(run.Writes, ClosingToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    LifecycleGate.Release();
                }
                lock (StateLock)
                {
                    run.WarmVerdict.TrySetResult(Block is not null);
                    _settle = null;
                    run.Completion.TrySetResult();
                }
            }
            catch (Exception exception)
            {
                lock (StateLock)
                {
                    _settle = null;
                    run.WarmVerdict.TrySetException(exception);
                    run.Completion.TrySetException(exception);
                }
            }
        }

        void DeclineWarmStart(RootFailureKind kind)
        {
            lock (StateLock)
            {
                if (_settle is { } run)
                {
                    run.Decline = kind;
                    // Kept with the kind: a later rescan that secures the directory clears the slot's own record.
                    run.DeclineDirectoryFailure = _cacheSlot.DirectoryFailure;
                    run.WarmVerdict.TrySetResult(false);
                }
            }
        }

        /// <summary>
        ///     A cache-only view lends no private fallback block: it is not the cache, whether the view joined the
        ///     settle that produced it or opened afterwards. The view records the refusal that block was published
        ///     with. The caller holds <see cref="StateLock" />.
        /// </summary>
        void DeclinePrivateFallbackLocked(IndexView view)
        {
            if (view.Options.CacheMode == CacheMode.ExistingOnly &&
                _published is { Facts.PrivateFallbackRefusal: { } refusal })
            {
                RecordViewDeclineLocked(view, refusal.Kind, refusal.DirectoryFailure);
            }
        }

        static void RecordViewDeclineLocked(IndexView view, RootFailureKind kind, string? directoryFailure = null) =>
            view.OpenFailure = new RootFailure(kind, DescribeExistingOnlyRefusal(view.Root, kind, directoryFailure));

        /// <summary>
        ///     The refusal sentence of a <see cref="CacheMode.ExistingOnly" /> open that found no adoptable block:
        ///     the block is in use for <see cref="RootFailureKind.InUse" />, the directory's own reason for
        ///     <see cref="RootFailureKind.CacheDirectoryUnusable" />, otherwise the block is unusable.
        /// </summary>
        static string DescribeExistingOnlyRefusal(RootKey root, RootFailureKind kind, string? directoryFailure)
        {
            var reason = kind switch
            {
                RootFailureKind.InUse => "cache block is in use by another FileIndex",
                RootFailureKind.CacheDirectoryUnusable => directoryFailure,
                _ => "no usable cache (missing, corrupt, or incompatible)"
            };
            return $"Root {root}: {reason} and CacheMode.ExistingOnly forbids a scan.";
        }

        internal async Task AttachToCurrentBlockAsync(IndexView view, CancellationToken cancellationToken)
        {
            await WriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                RootBlock? current;
                lock (StateLock)
                {
                    current = Block;
                }
                var bound = current is null ? null : view.BindBlock(current.Mapped);
                lock (StateLock)
                {
                    _views.Add(view);
                    view.Block = bound;
                }
            }
            finally
            {
                WriteGate.Release();
            }
        }
    }
}
