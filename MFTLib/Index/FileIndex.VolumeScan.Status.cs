namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        public RootStatus DescribeLocked(IndexView view)
        {
            var resolved = view.Resolved;
            // The platform reports no serial as zero; the public status reports it as null.
            ulong? serial = resolved.VolumeSerial != 0 ? resolved.VolumeSerial : null;
            // A dump's virtual volume is no live volume and never raises a watch state change.
            var volume = resolved.Kind.IsDump ? null : resolved.Volume;
            if (view.OpenFailure is { } declined)
            {
                return new RootStatus(view.Root, RootState.Failed)
                {
                    Volume = volume,
                    VolumeSerial = serial,
                    Failure = declined,
                    Producer = resolved.Kind.ProducerKind,
                    Watch = DescribeWatchLocked(view)
                };
            }
            var root = view.Root;
            var unavailable = resolved.MftUnavailable ?? _scanFailure?.MftUnavailable;
            if (_published is not { } published || view.Block is not { } rootBlock)
            {
                // Offline here is a root absent at open, which never reached selection.
                var reachedSelection = BlocklessState != RootState.Offline;
                return new RootStatus(root, BlocklessState)
                {
                    Volume = reachedSelection ? volume : null,
                    VolumeSerial = reachedSelection ? serial : null,
                    Failure = _scanFailure?.Failure,
                    Watch = DescribeWatchLocked(view),
                    Producer = reachedSelection ? resolved.Kind.ProducerKind : null,
                    MftUnavailable = reachedSelection ? unavailable : null
                };
            }

            if (!rootBlock.View.IsPresent)
            {
                // A directory view whose directory is out of the block (renamed away, or not yet created) reads as
                // offline with no block: the volume block stays mapped and watched, and a later batch can bring it back.
                return new RootStatus(root, RootState.Offline)
                {
                    Volume = volume,
                    VolumeSerial = serial,
                    Watch = DescribeWatchLocked(view),
                    Producer = resolved.Kind.ProducerKind,
                    MftUnavailable = unavailable
                };
            }

            var facts = published.Facts;
            var block = rootBlock.Block;
            ref readonly var header = ref block.Header;
            var (liveRowCount, liveFileCount) = BlockHeader.ReadLiveCounts(in header);
            return new RootStatus(root, RootState.Ready)
            {
                Volume = volume,
                VolumeSerial = serial,
                Failure = _scanFailure?.Failure,
                Producer = resolved.Kind.ProducerKind,
                MftUnavailable = unavailable,
                Block = new RootBlockStatus
                {
                    Origin = facts.Origin,
                    CacheLocation = facts.CacheLocation,
                    LiveRowCount = liveRowCount,
                    LiveFileCount = liveFileCount,
                    ScanTimestamp = header.ScanTimestampUtc,
                    Generation = block.Generation,
                    IsCapacityExhausted = header.IsCapacityExhausted,
                    SkippedRecordCount = facts.SkippedRecordCount,
                    AccessDeniedSubtreeCount = header.AccessDeniedSubtreeCount
                },
                Watch = DescribeWatchLocked(view)
            };
        }

        /// <summary>
        ///     The root's <see cref="RootWatchStatus.State" />, from its watch records:
        ///     <see cref="WatchState.Recovering" /> while a recovery of the root is queued or
        ///     running or a scan of the watched root retries after a lost catch-up, the current
        ///     instance's slot while it runs,
        ///     <see cref="WatchState.Faulted" /> for a faulted instance or a failed or refused
        ///     start, <see cref="WatchState.CatchingUp" /> while the watch is requested and its
        ///     replacement has not registered yet, and <see cref="WatchState.NotStarted" />
        ///     otherwise. The caller holds <see cref="FileIndex.StateLock" />.
        /// </summary>
        WatchState GetWatchStateLocked()
        {
            if (_retriedLostCatchUp is not null || _recoveryPhase == RecoveryState.Recovering)
            {
                return WatchState.Recovering;
            }

            if (Current is { } instance)
            {
                return instance.CatchUp.State;
            }

            if (_refusedStartFault is not null)
            {
                return WatchState.Faulted;
            }

            return AnyRequestLocked ? WatchState.CatchingUp : WatchState.NotStarted;
        }

        double? GetCatchUpFractionLocked(WatchState state) =>
            state == WatchState.CatchingUp ? Current?.CatchUpFraction : null;

        /// <summary>
        ///     The one builder of a root's <see cref="RootWatchStatus" />, shared by
        ///     <see cref="Status" /> and the events <see cref="FileIndex.WatchChanged" /> delivers. An event is
        ///     only ever noted for a root with a block: a watch is requested only against a block,
        ///     and blocks are never removed. The caller holds <see cref="FileIndex.StateLock" />.
        /// </summary>
        RootWatchStatus DescribeWatchLocked(IndexView view)
        {
            var state = GetWatchStateLocked();
            return new RootWatchStatus
            {
                IsSupported = HasWatchableBlockLocked(),
                IsRequested = IsRequestedLocked(view),
                State = state,
                CatchUpFraction = GetCatchUpFractionLocked(state),
                Version = _watchVersion,
                FailureMessage = _watchFailureMessage,
                ConsecutiveLostCatchUps = _consecutiveLostCatchUps,
                IsRecoveryStopped = IsRecoveryStoppedLocked,
                CheckpointLoss = _checkpointLoss
            };
        }

        public bool HasWatchableBlockLocked() => WatchSourceOrNull is not null && FindWatchableRootBlockLocked() is not null;

        bool IsWatchingLocked(IndexView view) => IsRequestedLocked(view) ||
            (!AnyRequestLocked && _retiring is not null);

        public UsnJournalSettings QueryUsnJournalSettings()
        {
            if (Resolved.Kind.IsDump)
            {
                throw new InvalidOperationException(
                    MftIndexSource.FormatUnavailable(Volume, MftIndexSource.NoJournalSettingsReason));
            }

            if (Resolved is not { Kind.ProducerKind: ProducerKind.Mft, Volume: { } volume })
            {
                throw new InvalidOperationException(
                    $"Root {Root} is walked rather than read from the MFT, so it has no USN journal settings.");
            }

            return UsnJournalSettingsQuery.Query(volume);
        }
    }
}
