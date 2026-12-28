using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     Elevated-side broker logic. One control pipe carries requests; each root operation (one
///     scan, or one watch) runs on its own pipe, so volumes never share a stream, a write lock or
///     a failure. A scan arms the journal cursor BEFORE scanning, so changes made during the scan
///     are replayed by catch-up. Volume access is injected so the core is testable without real
///     elevation; <see cref="CreateDefault(TimeProvider)" /> wires the real MFTLib seams.
/// </summary>
sealed partial class JournalBrokerHost
{
    // The processing step a watch publishes while it ships one journal batch.
    const string JournalBatchStep = "journal batch";

    readonly IVolumeAccess _volumeAccess;
    readonly TimeProvider _timeProvider;
    readonly Func<BrokerDiagnosticsLogFilter?> _createLogFilter;

    /// <summary>Builds a host over injected volume access, so it runs without real elevation in tests.</summary>
    /// <param name="volumeAccess">The volume operations this host can serve.</param>
    /// <param name="timeProvider">The clock of host timeouts, heartbeats and progress throttles.</param>
    /// <param name="processorCount">The parse-thread budget every running scan shares; null is <see cref="Environment.ProcessorCount" />.</param>
    /// <param name="createLogFilter">Creates a fresh diagnostics filter per watch; null uses process diagnostics configuration and the real resolver.</param>
    public JournalBrokerHost(
        IVolumeAccess volumeAccess,
        TimeProvider timeProvider,
        int? processorCount = null,
        Func<BrokerDiagnosticsLogFilter?>? createLogFilter = null)
    {
        _volumeAccess = volumeAccess;
        _timeProvider = timeProvider;
        ParseThreads = new ParseThreadAllocator(processorCount ?? Environment.ProcessorCount);
        _createLogFilter = createLogFilter ?? (() => BrokerDiagnostics.CreateLogFilter());
    }

    /// <summary>The parse-thread budget every scan on this host is admitted to.</summary>
    internal ParseThreadAllocator ParseThreads { get; }

    // One watch channel: stream this volume's journal from the requested cursor until the
    // channel is cancelled (its pipe closed or the session ended) or the watch fails. The loop
    // publishes WaitingOnVolume before each read, which heartbeats however long the journal stays
    // quiet, and Processing while it ships a batch.
    async Task StreamWatchAsync(VolumeChannel channel, UsnJournalCursor since, CancellationToken cancellationToken)
    {
        var volume = channel.Volume;
        var yieldedAny = false;
        IFileNameLookup? catchUpLookup = null;
        try
        {
            // One journal query both bounds the backlog and resolves a sentinel start to the tip.
            channel.Pipe.WaitingOnVolume();
            var tip = _volumeAccess.QueryCursor(volume);
            var effectiveSince = since.JournalIdentifier == 0 ? tip : since;
            var caughtUpReported = ReachedTip(effectiveSince, tip);
            (double Fraction, long Timestamp) lastProgress = default;

            // Diagnostics writes produce journal entries of their own. Skip empty filtered batches:
            // even an empty JournalBatch would get logged and produce another read.
            var logFilter = _createLogFilter();
            var batches = _volumeAccess.WatchVolume(volume, effectiveSince, channel.Pipe, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            await using var batchesLifetime = batches.ConfigureAwait(false);
            if (caughtUpReported)
            {
                await channel.Pipe.WriteFrameAsync(new CaughtUpFrame(), cancellationToken)
                    .ConfigureAwait(false);
            }

            while (true)
            {
                channel.Pipe.WaitingOnVolume();
                if (!await batches.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                channel.Pipe.Processing(JournalBatchStep);
                var (entries, cursor) = batches.Current;
                yieldedAny = true;
                var filtered = logFilter?.Filter(volume, entries) ?? entries;
                if (filtered.Length > 0)
                {
                    var batch = CreateWatchBatch(channel, (filtered, cursor), tip, caughtUpReported,
                        ref catchUpLookup, cancellationToken);
                    await channel.Pipe.WriteFrameAsync(batch, cancellationToken).ConfigureAwait(false);
                }

                var reachedTip = !caughtUpReported && ReachedTip(cursor, tip);
                if (reachedTip)
                {
                    catchUpLookup?.Dispose();
                    catchUpLookup = null;
                }

                if (!caughtUpReported && NextWatchCatchUpSample(effectiveSince, tip, cursor, lastProgress) is { } sample)
                {
                    await channel.Pipe.WriteFrameAsync(new WatchCatchUpProgressFrame(sample.Fraction), cancellationToken)
                        .ConfigureAwait(false);
                    lastProgress = sample;
                }

                if (reachedTip)
                {
                    await channel.Pipe.WriteFrameAsync(new CaughtUpFrame(), cancellationToken)
                        .ConfigureAwait(false);
                    caughtUpReported = true;
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException
                                          and not ClientDisconnectedException)
        {
            // A failure ends this channel's watch with its Error frame. There is no resume from
            // the current journal position, because a consumer that applied batches from the far
            // side of a lost replay gap would advance past USN records nothing will ever replay and
            // diverge from the volume in silence. A rescan is the only recovery.
            await WriteChannelErrorAsync(channel, DescribeWatchFailure(volume, since, yieldedAny, exception),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            catchUpLookup?.Dispose();
        }
    }

    JournalBatchFrame CreateWatchBatch(VolumeChannel channel, (UsnJournalEntry[] Entries, UsnJournalCursor Cursor) batch,
        UsnJournalCursor tip, bool caughtUp, ref IFileNameLookup? catchUpLookup, CancellationToken cancellationToken)
    {
        var (entries, cursor) = batch;
        var crossesTip = !caughtUp && HasEntryAtOrAboveTip(entries, cursor, tip);
        if (crossesTip)
        {
            catchUpLookup?.Dispose();
            catchUpLookup = null;
        }

        var fileNames = ResolveLinkChanges(channel, entries, !caughtUp && !crossesTip, ref catchUpLookup, cancellationToken);
        return new JournalBatchFrame(cursor, entries, fileNames);
    }

    (double Fraction, long Timestamp)? NextWatchCatchUpSample(UsnJournalCursor since, UsnJournalCursor tip,
        UsnJournalCursor cursor, (double Fraction, long Timestamp) previous)
    {
        if (since.JournalIdentifier != tip.JournalIdentifier || cursor.JournalIdentifier != tip.JournalIdentifier ||
            tip.NextUsn <= since.NextUsn || cursor.NextUsn <= since.NextUsn)
        {
            return null;
        }

        var timestamp = _timeProvider.GetTimestamp();
        if (cursor.NextUsn >= tip.NextUsn)
        {
            return (1.0, timestamp);
        }

        if (previous.Fraction > 0 &&
            _timeProvider.GetElapsedTime(previous.Timestamp, timestamp) < BrokerLiveness.ProgressThrottleInterval)
        {
            return null;
        }

        // Widen before subtracting; reserve one for a cursor that reached the tip.
        var replayed = (decimal)cursor.NextUsn - since.NextUsn;
        var span = (decimal)tip.NextUsn - since.NextUsn;
        var fraction = Math.Min(Math.BitDecrement(1.0), (double)(replayed / span));
        return fraction > previous.Fraction ? (fraction, timestamp) : null;
    }

    // USN offsets from different journal generations are not comparable.
    static bool ReachedTip(UsnJournalCursor cursor, UsnJournalCursor tip) =>
        cursor.JournalIdentifier == tip.JournalIdentifier && cursor.NextUsn >= tip.NextUsn;

    static bool HasEntryAtOrAboveTip(UsnJournalEntry[] entries, UsnJournalCursor cursor, UsnJournalCursor tip) =>
        cursor.JournalIdentifier == tip.JournalIdentifier && entries.Any(entry => entry.Usn >= tip.NextUsn);

    // A failed cached-cursor startup gets rescan wording only when the journal now proves that
    // position is lost. Unknown journal state preserves the original error, as do sentinel starts
    // and failures after batches have flowed.
    static string DescribeWatchFailure(VolumeKey volume, UsnJournalCursor since, bool yieldedAny, Exception exception)
    {
        if (yieldedAny || since.JournalIdentifier == 0 ||
            JournalCheckpointCheck.Check(volume, since,
                JournalCheckpointLossDetection.LiveWatch) is null)
        {
            return exception.Message;
        }

        var cursorText = FormattableString.Invariant($"{since.JournalIdentifier}:{since.NextUsn}");
        return $"Volume {volume} cannot resume its live watch from journal cursor {cursorText}: " +
               $"{exception.Message}. The records between that cursor and the current journal position " +
               "are gone, so this volume needs a rescan before it can be watched again.";
    }
}
