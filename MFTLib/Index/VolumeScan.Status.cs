namespace MFTLib.Index;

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
                Watch = Watch.DescribeLocked(view)
            };
        }
        var root = view.Root;
        var unavailable = resolved.MftUnavailable ?? Block.ScanFailureLocked?.MftUnavailable;
        if (Block.FactsLocked is not { } facts || view.Block is not { } rootBlock)
        {
            // Offline here is a root absent at open, which never reached selection.
            var reachedSelection = Block.BlocklessStateLocked != RootState.Offline;
            return new RootStatus(root, Block.BlocklessStateLocked)
            {
                Volume = reachedSelection ? volume : null,
                VolumeSerial = reachedSelection ? serial : null,
                Failure = Block.ScanFailureLocked?.Failure,
                Watch = Watch.DescribeLocked(view),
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
                Watch = Watch.DescribeLocked(view),
                Producer = resolved.Kind.ProducerKind,
                MftUnavailable = unavailable
            };
        }

        var block = rootBlock.Block;
        ref readonly var header = ref block.Header;
        var (liveRowCount, liveFileCount) = BlockHeader.ReadLiveCounts(in header);
        return new RootStatus(root, RootState.Ready)
        {
            Volume = volume,
            VolumeSerial = serial,
            Failure = Block.ScanFailureLocked?.Failure,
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
            Watch = Watch.DescribeLocked(view)
        };
    }

    public UsnJournalSettings QueryUsnJournalSettings()
    {
        if (Context.Resolved.Kind.IsDump)
        {
            throw new InvalidOperationException(
                MftIndexSource.FormatUnavailable(Context.Volume, MftIndexSource.NoJournalSettingsReason));
        }

        if (Context.Resolved is not { Kind.ProducerKind: ProducerKind.Mft, Volume: { } volume })
        {
            throw new InvalidOperationException(
                $"Root {Context.Root} is walked rather than read from the MFT, so it has no USN journal settings.");
        }

        return UsnJournalSettingsQuery.Query(volume);
    }
}
