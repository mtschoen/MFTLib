using MFTLib.Index;

namespace MFTLib;

/// <summary>Scans one volume into a client-created block section on a channel of its own.</summary>
sealed partial class BrokerProcess
{
    /// <summary>
    ///     Scans one volume: sizes its block from the broker's volume query, creates the section,
    ///     and runs the scan on a volume channel of its own. The returned block belongs to the
    ///     caller. A catch-up the journal proved lost still returns the complete block, with
    ///     <see cref="BrokerScanResult.CatchUpLoss" /> set.
    /// </summary>
    /// <param name="request">The volume to scan, where the block file is created, and the identity it carries.</param>
    /// <param name="options">Freed-record inclusion for the scan.</param>
    /// <param name="progress">Destination for scanning and indexing progress; null reports none.</param>
    /// <param name="cancellationToken">Closes the channel and releases the section.</param>
    /// <exception cref="InvalidOperationException">The broker reported the scan failed.</exception>
    /// <exception cref="BrokerChannelLostException">The channel or the process was lost first.</exception>
    /// <exception cref="TimeoutException">The broker did not answer the volume query or the channel open within the reply timeout.</exception>
    internal async Task<BrokerScanResult> ScanVolumeAsync(MftBlockProduceRequest request,
        MftScanOptions options, IProgress<BlockWriteProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        var volume = request.Volume.Validated();
        NtfsVolumeInformation information;
        try
        {
            information = await QueryVolumeAsync(volume, cancellationToken).ConfigureAwait(false);
        }
        catch (BrokerChannelLostException exception) when (exception.Volume is null)
        {
            throw new BrokerChannelLostException(volume,
                $"Volume {volume} scan could not start: {exception.Message}", exception);
        }

        var location = new MftBlockCapacity.FileLocation(volume, request.BlockPath, request.VolumeSerial, request.DeleteOnClose)
        {
            Store = request.Store
        };
        var (sectionName, block, lifetime) = _createBlockSection(volume,
            MftBlockCapacity.CreateOptions(information, location,
                new BlockContentIdentity(request.CacheTag, request.ScanShape), request.MinimumCapacities));
        var sectionLifetime = new ReleaseOnce(lifetime);
        var section = new VolumeBlockSection(sectionName, block, sectionLifetime);
        try
        {
            return await ScanOnChannelAsync(volume, section, options, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            try
            {
                sectionLifetime.Release();
            }
            finally
            {
                block.Dispose();
            }

            throw;
        }
    }

    async Task<BrokerScanResult> ScanOnChannelAsync(VolumeKey volume, VolumeBlockSection section,
        MftScanOptions options, IProgress<BlockWriteProgress>? progress, CancellationToken cancellationToken)
    {
        var channel = await OpenChannelAsync(volume, new ArmAndScanFrame(section.SectionName, options.IncludeFreed, section.Block.DeletesOnClose, section.Block.Header.VolumeSerial), cancellationToken).ConfigureAwait(false);

        await using var ownedChannel = channel.ConfigureAwait(false);
        var collector = new ScanFrames(channel, progress);
        var armed = await collector.ReadArmedCursorAsync(cancellationToken).ConfigureAwait(false);
        var ready = await collector.ReadToScanReadyAsync(cancellationToken).ConfigureAwait(false);

        // The host cannot commit the file under a section it opened by name, so it leaves a cached block flushed but
        // incomplete. This side holds the file until the lifetime is released, so it finishes the block first.
        if (section.Block.FlushesOnCompletion)
        {
            await Task.Run(section.Block.CommitAndMarkComplete, cancellationToken).ConfigureAwait(false);
        }

        // The section is written: unpublish its name. The block's own view keeps it mapped.
        section.Lifetime.Release();
        var terminal = await collector.ReadTerminalAsync(cancellationToken).ConfigureAwait(false);
        var loss = terminal is CatchUpLostFrame catchUpLost ? catchUpLost.ToCheckpointLoss(volume) : null;
        return new BrokerScanResult(section.Block, ready.SkippedRecordCount, armed, loss);
    }

    readonly record struct VolumeBlockSection(string SectionName, BlockFile Block, ReleaseOnce Lifetime);

    // The flag is set before Dispose runs, so a lifetime whose Dispose throws is not disposed a second time.
    sealed class ReleaseOnce(IDisposable lifetime)
    {
        bool _released;

        public void Release()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            lifetime.Dispose();
        }
    }

    // Reads one scan channel in its only order: Cursor, ScanProgress*, ScanReady, then ScanCompleted
    // or CatchUpLost, then EOF. Heartbeats may arrive anywhere and are skipped. An Error frame fails
    // the scan with the host's message; any other frame out of order, or EOF before the terminal
    // frame, is a lost channel.
    sealed class ScanFrames(BrokerVolumeChannel channel, IProgress<BlockWriteProgress>? progress)
    {
        readonly BrokerChannelFrames _frames = new(channel, "scan");

        public async Task<UsnJournalCursor> ReadArmedCursorAsync(CancellationToken cancellationToken)
        {
            var frame = await _frames.ReadAsync("Cursor", cancellationToken).ConfigureAwait(false);
            return frame is CursorFrame cursor ? cursor.Cursor : throw _frames.OutOfOrder(frame, "Cursor");
        }

        public async Task<ScanReadyFrame> ReadToScanReadyAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                var frame = await _frames.ReadAsync("ScanReady", cancellationToken).ConfigureAwait(false);
                switch (frame)
                {
                    case ScanProgressFrame scanProgress:
                        progress?.Report(scanProgress.Progress);
                        break;

                    case ScanReadyFrame ready:
                        return ready;

                    default:
                        throw _frames.OutOfOrder(frame, "ScanProgress or ScanReady");
                }
            }
        }

        public async Task<BrokerFrame> ReadTerminalAsync(CancellationToken cancellationToken)
        {
            var terminal = await _frames.ReadAsync("ScanCompleted or CatchUpLost", cancellationToken)
                .ConfigureAwait(false);
            if (terminal is not (ScanCompletedFrame or CatchUpLostFrame))
            {
                throw _frames.OutOfOrder(terminal, "ScanCompleted or CatchUpLost");
            }

            await _frames.ReadClosureAsync(terminal, cancellationToken).ConfigureAwait(false);
            return terminal;
        }
    }
}
