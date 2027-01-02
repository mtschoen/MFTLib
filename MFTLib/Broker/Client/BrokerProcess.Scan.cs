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
        var collector = new ScanFrames(channel, section.Block, _timeProvider, progress);
        var armed = await collector.ReadArmedCursorAsync(cancellationToken).ConfigureAwait(false);
        var ready = await collector.ReadToScanReadyAsync(armed, cancellationToken).ConfigureAwait(false);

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

    // Reads Cursor, then LinkCapacity, LinkBatch and Scanning progress in their valid interleavings. ScanReady triggers
    // client-local Indexing and the actual posting build, which finishes before ready handling returns.
    // Heartbeats may arrive anywhere and are skipped. An Error frame fails
    // the scan with the host's message; any other frame out of order, or EOF before the terminal
    // frame, is a lost channel.
    sealed class ScanFrames(BrokerVolumeChannel channel, BlockFile block, TimeProvider timeProvider,
        IProgress<BlockWriteProgress>? progress)
    {
        readonly BrokerChannelFrames _frames = new(channel, "scan");
        readonly BlockWriter _writer = new(block);
        bool _capacityRead;
        long _writeSkipped;

        public async Task<UsnJournalCursor> ReadArmedCursorAsync(CancellationToken cancellationToken)
        {
            var frame = await _frames.ReadAsync("Cursor", cancellationToken).ConfigureAwait(false);
            return frame is CursorFrame cursor ? cursor.Cursor : throw _frames.OutOfOrder(frame, "Cursor");
        }

        public async Task<ScanReadyFrame> ReadToScanReadyAsync(UsnJournalCursor armed, CancellationToken cancellationToken)
        {
            while (true)
            {
                var frame = await _frames.ReadAsync("ScanReady", cancellationToken).ConfigureAwait(false);
                switch (frame)
                {
                    case ScanProgressFrame scanProgress when scanProgress.Progress.Phase == BlockScanPhase.Scanning:
                        progress?.Report(scanProgress.Progress);
                        break;

                    case ScanProgressFrame:
                        break;

                    case LinkCapacityFrame capacity when !_capacityRead:
                        if (!block.TryAdoptPublishedCursors(block.Header))
                        {
                            throw new InvalidDataException("The broker's base-row cursors do not fit the client block.");
                        }

                        block.ExtendLinkCapacity(capacity.Capacity);
                        _capacityRead = true;
                        break;

                    case LinkBatchFrame batch when _capacityRead:
                        WriteBatch(batch, cancellationToken);
                        break;

                    case ScanReadyFrame ready when _capacityRead:
                        _writer.SetJournalCursor(armed);
                        if (!_writer.NameRegionsNeedGrowth)
                        {
                            progress?.Report(BlockWriteProgress.Indexing);
                        }

                        await Task.Run(
                            () => _writer.Complete(timeProvider.GetUtcNow().UtcDateTime, null,
                                buildPostings: !_writer.NameRegionsNeedGrowth, cancellationToken: cancellationToken),
                            cancellationToken).ConfigureAwait(false);
                        return new ScanReadyFrame(ready.SkippedRecordCount + _writeSkipped);

                    default:
                        throw _frames.OutOfOrder(frame, "ScanProgress, LinkCapacity, LinkBatch or ScanReady");
                }
            }
        }

        void WriteBatch(LinkBatchFrame batch, CancellationToken cancellationToken)
        {
            if (_writer.NameRegionsNeedGrowth)
            {
                return;
            }

            using var access = block.TakeAccess();
            foreach (var (link, name) in batch.Links.Zip(batch.Names))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var refusal = MftBlockLinkSink.Instance.TryAddLink(_writer, access, in link, name);
                if (refusal == WriteRefusal.None)
                {
                    continue;
                }

                if (refusal == WriteRefusal.Links)
                {
                    throw new InvalidOperationException("The broker sent more links than its capacity frame planned.");
                }

                _writeSkipped++;
                _writer.MarkCapacityExhausted();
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
