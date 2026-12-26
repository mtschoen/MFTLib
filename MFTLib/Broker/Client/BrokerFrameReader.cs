using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     Reads the frames of one client pipe. Every failure other than cancellation surfaces as
///     <see cref="BrokerChannelLostException" /> naming the pipe's volume, or no volume for the
///     control pipe. A pipe that delivers no frame of any kind for <see cref="BrokerLiveness.StallLimit" />
///     while a read waits on it is closed and fails that read the same way. A check that runs late, as
///     after the machine sleeps, claims nothing until the host has had <see cref="BrokerLiveness.ResumeGrace" />.
/// </summary>
/// <remarks>
///     One timer serves the reader's whole life. It is armed for the limit, and each time it fires
///     without the limit having passed since the current read began it re-arms itself for the
///     remainder, so a frame costs a timestamp, not a timer. The clock starts when a read begins,
///     so time the consumer spends away from the pipe is not the host's silence. The timer does not
///     count the time the machine sleeps but the elapsed time does, so a check that runs later than
///     it was armed for says nothing about the host's silence: it re-arms for at least the grace.
///     Each read settles exactly once, as a frame or as a stall, under the reader's lock; a stall
///     that claims a read first wins even if the frame lands afterwards, and neither leaves state
///     for the next read.
/// </remarks>
sealed class BrokerFrameReader : IAsyncDisposable
{
    readonly Stream _stream;
    readonly VolumeKey? _volume;
    readonly string _channelTag;
    readonly TimeProvider _timeProvider;
    readonly Action _markFrameStarted;
    readonly Lock _gate = new();

    // Guarded by _gate.
    ITimer? _timer;
    PendingRead? _reading;
    long _readStarted;
    long _armedAt;
    TimeSpan _armedFor;
    bool _disposed;

    public BrokerFrameReader(Stream stream, VolumeKey? volume, string channelTag, TimeProvider timeProvider)
    {
        _stream = stream;
        _volume = volume?.Validated();
        _channelTag = channelTag;
        _timeProvider = timeProvider;
        _markFrameStarted = () => FrameStarted = true;
    }

    /// <summary>
    ///     Whether the latest read consumed any byte of a frame, including a frame it did not
    ///     finish because it failed or was cancelled.
    /// </summary>
    public bool FrameStarted { get; private set; }

    /// <summary>The next frame, or null once the host has closed its end.</summary>
    public async ValueTask<BrokerFrame?> ReadAsync(CancellationToken cancellationToken)
    {
        FrameStarted = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var read = new PendingRead(cancellation);
        BeginRead(read);
        try
        {
            var frame = await BrokerFrameStream.ReadFrameAsync(_stream, _channelTag, cancellation.Token,
                _markFrameStarted).ConfigureAwait(false);
            if (SettleAsFrame(read))
            {
                return frame;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
                                              or ObjectDisposedException or OperationCanceledException
                                          && HasStalled(read, cancellationToken))
        {
            throw await CloseStalledAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
                                              or ObjectDisposedException)
        {
            var pipe = _volume is { } volume ? $"Volume {volume} broker channel" : "The broker control pipe";
            throw new BrokerChannelLostException(_volume, $"{pipe} failed: {exception.Message}", exception);
        }
        finally
        {
            EndRead(read);
        }

        // A frame landed after the stall had claimed the read. Outside the try, so its catches do not close twice.
        throw await CloseStalledAsync().ConfigureAwait(false);
    }

    /// <summary>
    ///     Stops the stall timer and waits for a callback already running. The stream stays the
    ///     owner's to close.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        ITimer? timer;
        lock (_gate)
        {
            _disposed = true;
            timer = _timer;
            _timer = null;
        }

        if (timer is not null)
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    void BeginRead(PendingRead read)
    {
        lock (_gate)
        {
            _reading = read;
            _readStarted = _timeProvider.GetTimestamp();
            if (_timer is null && !_disposed)
            {
                _armedAt = _readStarted;
                _armedFor = BrokerLiveness.StallLimit;
                _timer = _timeProvider.CreateTimer(_ => CheckStall(), null, BrokerLiveness.StallLimit,
                    Timeout.InfiniteTimeSpan);
            }
        }
    }

    // The frame wins unless the stall claimed this read first.
    bool SettleAsFrame(PendingRead read)
    {
        lock (_gate)
        {
            if (read.Stalled)
            {
                return false;
            }

            read.Settled = true;
            return true;
        }
    }

    void EndRead(PendingRead read)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_reading, read))
            {
                _reading = null;
            }
        }
    }

    bool HasStalled(PendingRead read, CancellationToken callerToken)
    {
        lock (_gate)
        {
            return read.Stalled && !callerToken.IsCancellationRequested;
        }
    }

    // The pipe is closed so the host reads EOF, its cue that this operation is over.
    async Task<BrokerChannelLostException> CloseStalledAsync()
    {
        await _stream.DisposeAsync().ConfigureAwait(false);
        return new BrokerChannelLostException(_volume,
            $"No frame from the broker for {BrokerLiveness.FormatSeconds(BrokerLiveness.StallLimit)} seconds",
            new TimeoutException("The stall limit passed."));
    }

    // Runs when the timer is due: a read that has waited the whole limit and has not settled is
    // claimed as stalled and cancelled, unless this check is late. Any other state re-arms the timer
    // for what is left of the limit, and a late check for no less than the grace.
    void CheckStall()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var late = _timeProvider.GetElapsedTime(_armedAt) - _armedFor > BrokerLiveness.LateCheckTolerance;
            var waited = _timeProvider.GetElapsedTime(_readStarted);
            var overdue = _reading is { Settled: false } pending && waited >= BrokerLiveness.StallLimit
                ? pending
                : null;
            if (overdue is not null && !late)
            {
                overdue.Stalled = true;
                overdue.Cancellation.Cancel();
                return;
            }

            var next = _reading is null || waited >= BrokerLiveness.StallLimit
                ? BrokerLiveness.StallLimit
                : BrokerLiveness.StallLimit - waited;
            if (overdue is not null || (late && next < BrokerLiveness.ResumeGrace))
            {
                next = BrokerLiveness.ResumeGrace;
            }

            _armedAt = _timeProvider.GetTimestamp();
            _armedFor = next;
            _timer?.Change(next, Timeout.InfiniteTimeSpan);
        }
    }

    // One read's identity. Both flags are guarded by the reader's lock.
    sealed class PendingRead(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;

        public bool Settled { get; set; }

        public bool Stalled { get; set; }
    }
}
