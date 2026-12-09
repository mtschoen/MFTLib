using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     One volume's watch as <see cref="ScriptedWatchSource" /> hands it to the index. The test
///     scripts what its read yields and how it ends; a second disposal by the index throws, and
///     <see cref="ScriptedWatchSource" /> refuses to start another watch for the volume while this one is undisposed.
/// </summary>
public sealed class ScriptedVolumeWatch
{
    // Multi-reader: the read, its exit drain and disposal's drain may dequeue at the same time.
    readonly Channel<PendingItem> _items = Channel.CreateUnbounded<PendingItem>();

    readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<bool> _readEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Lock _drainLock = new();
    int _drainsInFlight;
    bool? _readEndedCancelled;
    Exception? _cancellationFailure;
    Exception? _completionFault;
    ScriptedVolumeWatchAdapter? _indexWatch;
    int _disposeCount;
    volatile bool _readStarted;

    internal ScriptedVolumeWatch(IndexWatchTarget target)
    {
        Target = target;
    }

    /// <summary>Identifies the watch the index requested, used by recorded starts and diagnostic messages.</summary>
    public VolumeKey Volume => Target.Volume;

    /// <summary>How many times the index disposed this watch; the index owes exactly one, and a second disposal throws.</summary>
    internal int DisposeCount => Volatile.Read(ref _disposeCount);

    /// <summary>True once anything has started reading this watch, which only the index's pump does.</summary>
    internal bool ReadStarted => _readStarted;

    /// <summary>Completes on the first disposal.</summary>
    internal Task Disposed => _disposed.Task;

    /// <summary>
    ///     Completes when the index's read of this watch ends; true when cancellation ended it. By then
    ///     the watch is closed and every unread item has settled.
    /// </summary>
    public Task<bool> ReadEnded => _readEnded.Task;

    IndexWatchTarget Target { get; }

    // ScriptedWatchSourceTests.ReadEnded_WaitsForADisposalDrainThatDequeuedAnUnreadItem
    // holds an already-dequeued receipt to verify ReadEnded waits for its settlement.
    /// <summary>Runs on a closing drain after it dequeues an unread item and before it settles it.</summary>
    internal Action? BeforeSettleUnread { get; set; }

    /// <summary>Delivers one journal batch and completes once the index's pump has taken the item after it.</summary>
    /// <param name="entries">The journal entries the batch carries.</param>
    /// <param name="cursor">The journal position after the batch.</param>
    /// <param name="cancellationToken">Stops the wait for the pump.</param>
    /// <returns>A task that completes when the pump is done with the batch.</returns>
    /// <exception cref="InvalidOperationException">The watch is closed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled before the pump took the batch.</exception>
    public Task PublishBatchAsync(IReadOnlyList<SyntheticJournalRecord> entries, SyntheticJournalCursor cursor, CancellationToken cancellationToken) =>
        Queue(ToBatch(entries, cursor)).WaitAsync(cancellationToken);

    /// <summary>Queues one journal batch without waiting; the returned task completes when the pump is done with it.</summary>
    /// <param name="entries">The journal entries the batch carries.</param>
    /// <param name="cursor">The journal position after the batch.</param>
    /// <returns>A task that completes when the pump is done with the batch.</returns>
    /// <exception cref="InvalidOperationException">The watch is closed.</exception>
    public Task QueueBatchAsync(IReadOnlyList<SyntheticJournalRecord> entries, SyntheticJournalCursor cursor) =>
        Queue(ToBatch(entries, cursor));

    static JournalBatch ToBatch(IReadOnlyList<SyntheticJournalRecord> entries, SyntheticJournalCursor cursor) =>
        new(entries.ToProduction(), cursor.JournalIdentifier, cursor.NextUsn, []);

    /// <summary>Delivers the caught-up marker and completes once the index's pump has taken the item after it.</summary>
    /// <param name="cancellationToken">Stops the wait for the pump.</param>
    /// <returns>A task that completes when the pump is done with the marker.</returns>
    /// <exception cref="InvalidOperationException">The watch is closed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> was cancelled before the pump took the marker.</exception>
    public Task PublishCaughtUpAsync(CancellationToken cancellationToken) => Queue(new VolumeCaughtUp()).WaitAsync(cancellationToken);

    /// <summary>Queues the caught-up marker without waiting; the returned task completes when the pump is done with it.</summary>
    /// <returns>A task that completes when the pump is done with the marker.</returns>
    /// <exception cref="InvalidOperationException">The watch is closed.</exception>
    internal Task QueueCaughtUp() => Queue(new VolumeCaughtUp());

    /// <summary>The volume's own watch fails: the index reports <see cref="WatchFaultKind.Volume" />.</summary>
    /// <param name="exception">The failure the volume's watch reports.</param>
    public void FailVolume(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var fault = new VolumeWatchFaultException(exception.Message, exception);
        _completionFault = fault;
        _items.Writer.TryComplete(fault);
    }

    /// <summary>
    ///     Queues a batch whose application fails: the index's pump throws <paramref name="exception" />
    ///     from inside its apply step, reports <see cref="WatchFaultKind.Apply" /> carrying that same
    ///     exception, and recovers automatically. Batches queued before it are applied first.
    /// </summary>
    /// <param name="exception">The failure the apply step throws.</param>
    /// <exception cref="InvalidOperationException">The watch is closed.</exception>
    public void FailApply(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Queue(new JournalBatch(new FailingEntryList(exception), 0, 0, []));
    }

    /// <summary>The channel is lost: the index reports <see cref="WatchFaultKind.Channel" />.</summary>
    /// <param name="exception">The failure the read throws.</param>
    public void LoseChannel(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        _completionFault = exception;
        _items.Writer.TryComplete(exception);
    }

    /// <summary>The read ends normally, which the index also treats as a lost channel.</summary>
    public void End() => _items.Writer.TryComplete();

    /// <summary>
    ///     Makes a cancelled read throw <paramref name="exception" /> instead of
    ///     <see cref="OperationCanceledException" />, the way a pipe closed under a pending read
    ///     surfaces as an I/O error.
    /// </summary>
    /// <param name="exception">The failure a cancelled read throws.</param>
    internal void FailOnCancellation(Exception exception) => _cancellationFailure = exception;

    /// <summary>Writes one item and returns the task that completes once the pump has finished with it, without waiting.</summary>
    internal Task Queue(WatchStreamItem item)
    {
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_items.Writer.TryWrite(new PendingItem(item, consumed)))
        {
            throw new InvalidOperationException($"The watch for volume {Volume} is closed.");
        }

        return consumed.Task;
    }

    /// <summary>The watch as the index reads and disposes it, through an adapter so no public type names the internal interface.</summary>
    internal IIndexVolumeWatch IndexWatch => _indexWatch ??= new ScriptedVolumeWatchAdapter(this);

    internal async IAsyncEnumerable<WatchStreamItem> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _readStarted = true;
        var cancelled = false;
        Exception? readFault = null;
        try
        {
            while (true)
            {
                PendingItem? pending;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    while (!_items.Reader.TryRead(out pending))
                    {
                        if (!await _items.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            yield break;
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    if (_cancellationFailure is { } failure)
                    {
                        readFault = failure;
                        throw failure;
                    }

                    throw;
                }
                catch (Exception ex)
                {
                    readFault = ex;
                    throw;
                }

                try
                {
                    yield return pending.Item;
                }
                finally
                {
                    pending.Consumed.TrySetResult();
                }
            }
        }
        finally
        {
            var isCancelled = cancelled || cancellationToken.IsCancellationRequested;
            Close(readFault ?? _completionFault, isCancelled ? cancellationToken : CancellationToken.None);
            lock (_drainLock)
            {
                _readEndedCancelled = isCancelled;
            }

            CompleteReadEndedOnceSettled();
        }
    }

    internal ValueTask DisposeWatchAsync()
    {
        var count = Interlocked.Increment(ref _disposeCount);
        Close(_completionFault);
        _disposed.TrySetResult();
        if (count > 1)
        {
            throw new InvalidOperationException($"The watch for volume {Volume} was disposed twice.");
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    ///     The one closure point every read exit and disposal reach: delivery fails fast from here on,
    ///     and each unread item settles with <paramref name="fault" />, or as cancelled without one.
    ///     A drain counts itself in before it can dequeue, so the read's end waits for every drain
    ///     still settling an item it took.
    /// </summary>
    void Close(Exception? fault, CancellationToken cancellationToken = default)
    {
        lock (_drainLock)
        {
            _drainsInFlight++;
        }

        try
        {
            _items.Writer.TryComplete();
            while (_items.Reader.TryRead(out var pending))
            {
                BeforeSettleUnread?.Invoke();
                if (fault is not null)
                {
                    pending.Consumed.TrySetException(fault);
                }
                else
                {
                    pending.Consumed.TrySetCanceled(cancellationToken);
                }
            }
        }
        finally
        {
            lock (_drainLock)
            {
                _drainsInFlight--;
            }

            CompleteReadEndedOnceSettled();
        }
    }

    /// <summary>Completes <see cref="ReadEnded" /> once the read has ended and no drain is still settling.</summary>
    void CompleteReadEndedOnceSettled()
    {
        bool cancelled;
        lock (_drainLock)
        {
            if (_drainsInFlight > 0 || _readEndedCancelled is not { } outcome)
            {
                return;
            }

            cancelled = outcome;
        }

        _readEnded.TrySetResult(cancelled);
    }

    sealed record PendingItem(WatchStreamItem Item, TaskCompletionSource Consumed);
}
