using System.Threading.Channels;
using MFTLib.Index;

namespace MFTLib;

/// <summary>Serves one volume's block scan and its journal catch-up on that volume's channel.</summary>
sealed partial class JournalBrokerHost
{
    // The processing step catch-up publishes, which a Stalled message names.
    const string CatchUpStep = "journal catch-up";

    // At most 256 journal buffers (64 KB each, 16 MB) per catch-up read, so each read can report progress.
    internal const int CatchUpBufferReadsPerCall = 256;

    // Frames: Cursor, then ScanProgress*, LinkCapacity and LinkBatch* may interleave. ScanReady triggers the client's
    // posting build and precedes one terminal frame - ScanCompleted
    // with no payload when catch-up held, or CatchUpLost when it failed and the live
    // journal proves the armed cursor lost - or Error at any point. A cancelled scan (its pipe closed, or the session
    // ended) writes nothing more. The progress frames are Scanning samples, then one Indexing sample once every row
    // is written. The pipe publishes Queued while admission waits, WaitingOnVolume around the cursor's volume open,
    // and Processing per parse chunk, per written slice, per flushed block range, around the catch-up target's query
    // (which opens the volume) and per bounded catch-up read, so a long scan keeps restarting its progress clock.
    async Task RunScanAsync(VolumeChannel channel, ArmAndScanFrame request, IBlockSectionWriter? blockSectionWriter,
        CancellationToken cancellationToken)
    {
        if (blockSectionWriter == null)
        {
            await WriteChannelErrorAsync(channel, "Block scans require the blockSectionWriter session parameter.",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            _ = request.RequireSectionName(channel.Volume);

            // A closed pipe cancels the wait and takes the scan out of the queue; its source never runs.
            channel.Pipe.Queued();
            var registration = await ParseThreads.AdmitAsync(cancellationToken).ConfigureAwait(false);
            ScanOutput output;
            // The scan's share of the budget is returned only once the pipeline below has
            // returned, and the pipeline returns only after the native parse has: the volume and
            // the section are released inside it, then the registration here.
            using (registration)
            {
                output = await ProduceBlockAsync(channel, request, blockSectionWriter,
                    registration.Allowance, cancellationToken).ConfigureAwait(false);
            }

            await EmitScanCompletionFramesAsync(channel, output, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
                                          and not ClientDisconnectedException)
        {
            await WriteChannelErrorAsync(channel, exception.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    async Task<ScanOutput> ProduceBlockAsync(VolumeChannel channel, ArmAndScanFrame request,
        IBlockSectionWriter blockSectionWriter, ParseThreadAllowance parseThreads,
        CancellationToken cancellationToken)
    {
        var progressChannel = Channel.CreateBounded<BlockWriteProgress>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });

        var pumpTask = Task.Run(
            () => RunProgressPumpAsync(channel.Pipe, progressChannel.Reader, _timeProvider, cancellationToken),
            CancellationToken.None);

        try
        {
            return await Task.Run(
                () => WriteBlockAsync(channel, request, blockSectionWriter,
                    parseThreads, progressChannel.Writer, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        // The pump is awaited before the completion frames are written. A client that disappeared
        // mid-scan is usually noticed by one of the pump's progress writes, and the
        // ClientDisconnectedException that write throws surfaces through this await, so the
        // channel ends here instead of writing completion frames nobody can receive.
        finally
        {
            await pumpTask.ConfigureAwait(false);
        }
    }

    async Task<ScanOutput> WriteBlockAsync(VolumeChannel channel, ArmAndScanFrame request,
        IBlockSectionWriter blockSectionWriter, ParseThreadAllowance parseThreads,
        ChannelWriter<BlockWriteProgress> progressWriter, CancellationToken cancellationToken)
    {
        try
        {
            var progressReporter = new DirectProgress<BlockWriteProgress>(value => progressWriter.TryWrite(value));

            // Armed before the scan starts, so every change the scan misses is replayed by catch-up.
            Hooks.ScanStarting?.Invoke(channel.Volume);
            channel.Pipe.WaitingOnVolume();
            var cursor = _volumeAccess.QueryCursor(channel.Volume);
            await channel.Pipe.WriteFrameAsync(new CursorFrame(cursor),
                cancellationToken).ConfigureAwait(false);

            var scanOptions = new MftScanOptions { IncludeFreed = request.IncludeFreed };
            var reporting = new BlockWriteReporting(progressReporter, channel.Pipe)
            {
                LinkFrames = new ScanFrameSink(channel.Pipe, cancellationToken)
            };
            // The section is written while the volume is parsed; disposing the source waits for the parse to return.
            // The serial the client stamped on its block is checked on the handle this scan parses, before any row.
            using var source = _volumeAccess.OpenVolumeScan(channel.Volume, parseThreads, reporting, scanOptions,
                request.ExpectedVolumeSerial, cancellationToken);
            var window = new ScanWindow(channel.Volume, cursor, _volumeAccess, source, channel.Pipe, cancellationToken);
            var target = new BlockSectionTarget(request.RequireSectionName(channel.Volume), request.DeleteOnClose);
            try
            {
                var result = blockSectionWriter.Write(target, cursor, source, scanOptions,
                    reporting with { Window = window }, cancellationToken);
                return new ScanOutput(cursor, result, window.Loss);
            }
            finally
            {
                window.LogLayoutQueries(channel.Tag);
            }
        }
        finally
        {
            progressWriter.TryComplete();
        }
    }

    // Regular same-phase samples are throttled. A phase change or normal completion flushes the newest
    // held sample without waiting for the interval; on a phase change the new sample follows immediately.
    internal static async Task RunProgressPumpAsync(HostPipeWriter pipe, ChannelReader<BlockWriteProgress> reader,
        TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var lastEmit = TimeSpan.Zero;
        BlockScanPhase? lastPhase = null;
        BlockWriteProgress? throttled = null;

        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.TryRead(out var progress))
                {
                    var now = timeProvider.GetElapsedTime(started);
                    if (progress.Phase != lastPhase || now - lastEmit >= BrokerLiveness.ProgressThrottleInterval)
                    {
                        // A phase change must not drop the newest sample the throttle held back from the old phase.
                        if (progress.Phase != lastPhase && throttled is { } held)
                        {
                            await pipe.WriteFrameAsync(
                                new ScanProgressFrame(held),
                                cancellationToken).ConfigureAwait(false);
                        }

                        lastPhase = progress.Phase;
                        lastEmit = now;
                        throttled = null;
                        var progressToEmit = progress;
                        await pipe.WriteFrameAsync(
                            new ScanProgressFrame(progressToEmit),
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        throttled = progress;
                    }
                }
            }

            // The channel completed normally: flush the newest report the throttle window held
            // back, so the last pre-completion value reaches the client instead of being dropped.
            // Cancellation must not reach this flush - a cancelled scan emits no partial final frame.
            if (throttled is { } pending)
            {
                await pipe.WriteFrameAsync(
                    new ScanProgressFrame(pending),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // aislop-ignore-next-line SwallowedException -- intentional clean shutdown of progress pump when scan completes or is cancelled
        }
    }

    sealed class ScanFrameSink(HostPipeWriter pipe, CancellationToken cancellationToken) : IBlockScanFrameSink
    {
        public void Capacity(uint capacity) => Write(new LinkCapacityFrame(capacity));

        public void Batch(MftScannedLink[] links, string[] names) => Write(new LinkBatchFrame(links, names));

        // The scan owns this dedicated worker thread; each frame write finishes before the next link is accepted.
        void Write(BrokerFrame frame) => pipe.WriteFrameAsync(frame, cancellationToken).GetAwaiter().GetResult();
    }

    // What a finished block scan hands to its completion frames.
    readonly record struct ScanOutput(UsnJournalCursor Cursor, BlockWriteResult WriteResult, JournalCheckpointLoss? Loss);

    async Task EmitScanCompletionFramesAsync(VolumeChannel channel, ScanOutput output,
        CancellationToken cancellationToken)
    {
        await channel.Pipe.WriteFrameAsync(
            new ScanReadyFrame(output.WriteResult.SkippedRecordCount),
            cancellationToken).ConfigureAwait(false);

        if (output.Loss is { } loss)
        {
            await ReportLossAsync(channel, loss, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            CatchUp(channel, output.Cursor, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ReportFailedCatchUpAsync(channel, output.Cursor, exception, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await channel.Pipe.WriteFrameAsync(
            new ScanCompletedFrame(),
            cancellationToken).ConfigureAwait(false);
    }

    // Reads from the armed cursor to a fixed target: the journal's tip, queried once after the block is
    // written. The tip moves while catch-up reads, so waiting for a read that finds nothing new could hold a
    // finished scan open for as long as the volume stays busy. Three invariants make the target safe:
    //   - Every change the scan could have missed lies between the armed cursor and the target, because the
    //     cursor is armed before the scan starts and the target is queried after it ends.
    //   - Nothing is applied here: the entries are discarded, and the watch starts from the armed cursor in
    //     the block's header, not from the target. It delivers a change on either side of the target once.
    //   - Success proves only that the journal held the armed cursor when catch-up began reading. The first
    //     read always runs, even when the target equals the armed cursor, because that read is the proof. A
    //     later trim that overtakes catch-up's own position fails its next read; one that passes only the armed
    //     cursor is reported by the watch.
    // Reads are calls of at most CatchUpBufferReadsPerCall buffers, republishing progress after each advancing
    // call. A read that finds nothing new also ends catch-up. A throwing query or read, or entries without
    // advancement, fails it; the caller classifies the journal loss.
    void CatchUp(VolumeChannel channel, UsnJournalCursor armed, CancellationToken cancellationToken)
    {
        channel.Pipe.Processing(CatchUpStep);
        cancellationToken.ThrowIfCancellationRequested();
        var target = _volumeAccess.QueryCursor(channel.Volume);
        channel.Pipe.Processing(CatchUpStep);
        var cursor = armed;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (chunk, updated) = _volumeAccess.ReadJournal(channel.Volume, cursor, CatchUpBufferReadsPerCall);
            if (updated == cursor)
            {
                if (chunk.Length != 0)
                {
                    throw new InvalidOperationException(FormattableString.Invariant(
                        $"Volume {channel.Volume} catch-up read returned {chunk.Length} entries without advancing its cursor {cursor.JournalIdentifier}:{cursor.NextUsn}."));
                }

                return;
            }

            cursor = updated;
            channel.Pipe.Processing(CatchUpStep);
        } while (!ReachedTip(cursor, target));
    }

    // The failure is never classified from the exception: the journal read throws the same
    // exception for a trimmed journal, a vanished volume and a failed read. The live journal is the
    // classifier. A proven loss of the armed cursor is CatchUpLost; a cursor still retained, or a
    // journal that cannot answer, is an ordinary volume error on this scan.
    static async Task ReportFailedCatchUpAsync(VolumeChannel channel, UsnJournalCursor armed, Exception exception,
        CancellationToken cancellationToken)
    {
        var loss = JournalCheckpointCheck.Check(channel.Volume, armed,
            JournalCheckpointLossDetection.ScanCatchUp);
        if (loss is null)
        {
            await WriteChannelErrorAsync(channel, exception.Message, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReportLossAsync(channel, loss, cancellationToken).ConfigureAwait(false);
    }

    static Task ReportLossAsync(VolumeChannel channel, JournalCheckpointLoss loss,
        CancellationToken cancellationToken)
    {
        var facts = new BrokerCatchUpLoss(loss.Cause, loss.CheckpointUsn, loss.FirstUsn, loss.NextUsn,
            loss.JournalSettings.AllocationDelta, loss.JournalSettings.MaximumSize, loss.BytesBehind,
            loss.SizeThatWouldHaveRetained);
        return channel.Pipe.WriteFrameAsync(new CatchUpLostFrame(facts), cancellationToken);
    }
}
