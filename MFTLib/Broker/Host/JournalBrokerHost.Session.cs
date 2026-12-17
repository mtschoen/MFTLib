namespace MFTLib;

/// <summary>The control pipe: reads requests, runs each on its own task, and ends the session.</summary>
sealed partial class JournalBrokerHost
{
    /// <summary>
    ///     Serve a broker session. Reads request frames from <paramref name="control" /> and runs
    ///     each on its own task, so a slow request never delays another's reply; control writes
    ///     are serialized by a control-only lock. One heartbeat sender thread visits every pipe
    ///     for as long as the session runs. <c>OpenChannel</c> connects the named volume pipe
    ///     through <paramref name="connectChannel" /> and serves one scan or one watch on it, on
    ///     its own task. <c>QueryVolume</c> and <c>GrowUsnJournal</c> answer with one reply or one
    ///     <c>Error</c> carrying the request id.
    ///     The session ends when the control pipe reaches EOF, when a control reply finds the
    ///     pipe gone, or when <paramref name="cancellationToken" /> is cancelled. Ending cancels
    ///     every channel and waits for their tasks up to <see cref="BrokerLiveness.ControlClosedGracePeriod" />
    ///     on the host's clock, then returns even if an operation ignores its cancellation.
    /// </summary>
    /// <param name="control">The connected control pipe.</param>
    /// <param name="connectChannel">Connects a volume pipe the client created and named.</param>
    /// <param name="blockSectionWriter">
    ///     Writes packed rows into the client-created section. Null serves a watch-only session;
    ///     a scan channel on such a session ends with one <c>Error</c> frame.
    /// </param>
    /// <param name="cancellationToken">Ends the session.</param>
    public async Task ServeAsync(Stream control, BrokerChannelConnector connectChannel,
        IBlockSectionWriter? blockSectionWriter, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(connectChannel);

        using var session = new ControlSession(control, connectChannel, blockSectionWriter, _timeProvider,
            Hooks.HeartbeatVisited, cancellationToken);
        try
        {
            // A malformed control frame throws InvalidDataException and ends the session.
            while (await BrokerFrameStream.ReadFrameAsync(control, BrokerDiagnostics.ControlChannel, session.Token)
                       .ConfigureAwait(false) is { } request)
            {
                session.Tasks.Track(HandleControlRequestAsync(session, request));
            }
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
            // The session was ended by the caller or by a control reply that found the pipe gone;
            // either way the drain below is what remains to do.
        }
        finally
        {
            await session.EndAsync().ConfigureAwait(false);
            await DrainAsync(session.Tasks).ConfigureAwait(false);
        }
    }

    async Task HandleControlRequestAsync(ControlSession session, BrokerFrame request)
    {
        // Off the read loop at once, so a request that blocks in its source never delays the next
        // request's read or reply.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            await AnswerControlRequestAsync(session, request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session.Token.IsCancellationRequested)
        {
            // The session is ending; its drain accounts for this request.
        }
        catch (ClientDisconnectedException)
        {
            // A reply that cannot reach the client ends the whole session: there is nobody left to
            // serve, so every channel is cancelled and the control read loop returns.
            await session.EndAsync().ConfigureAwait(false);
        }
    }

    async Task AnswerControlRequestAsync(ControlSession session, BrokerFrame request)
    {
        var requestId = GetRequestId(request);
        try
        {
            switch (request)
            {
                case OpenChannelFrame openChannel:
                    await OpenChannelAsync(session, openChannel).ConfigureAwait(false);
                    break;

                case QueryVolumeFrame queryVolume:
                    await HandleQueryVolumeAsync(session, queryVolume).ConfigureAwait(false);
                    break;

                case GrowUsnJournalFrame growUsnJournal:
                    await HandleGrowUsnJournalAsync(session, growUsnJournal).ConfigureAwait(false);
                    break;

                default:
                    await WriteControlErrorAsync(session, requestId,
                        $"{request.Kind} is not a control request").ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException exception) when (!session.Token.IsCancellationRequested)
        {
            // A source cancelled on its own while the session is alive: the request failed, and
            // it still gets its one reply.
            await WriteControlErrorAsync(session, requestId, exception.Message).ConfigureAwait(false);
        }
    }

    static uint GetRequestId(BrokerFrame frame) => frame switch
    {
        OpenChannelFrame openChannel => openChannel.RequestId,
        QueryVolumeFrame queryVolume => queryVolume.RequestId,
        GrowUsnJournalFrame growUsnJournal => growUsnJournal.RequestId,
        ChannelOpenedFrame channelOpened => channelOpened.RequestId,
        VolumeInfoFrame volumeInfo => volumeInfo.RequestId,
        UsnJournalGrowthResultFrame growthResult => growthResult.RequestId,
        ErrorFrame error => error.RequestId,
        _ => 0
    };

    static Task WriteControlFrameAsync(ControlSession session, BrokerFrame frame)
    {
        // An ended session writes nothing more; checking first also keeps a request the grace
        // period abandoned off the session's lock once the session is disposed.
        session.Token.ThrowIfCancellationRequested();
        return session.ControlPipe.WriteFrameAsync(frame, session.Token);
    }

    static Task WriteControlErrorAsync(ControlSession session, uint requestId, string message)
    {
        return WriteControlFrameAsync(session, new ErrorFrame(requestId, message));
    }

    // Waits for every tracked task, including tasks tracked while waiting, until all have ended
    // or the grace period has passed on the host's clock. A task still running then is abandoned:
    // the session is ending and the process exits after ServeAsync returns. A task that faulted
    // rethrows here, because nothing else observes it.
    internal async Task DrainAsync(SessionTasks tasks)
    {
        using var stopDeadline = new CancellationTokenSource();
        var deadline = Task.Delay(BrokerLiveness.ControlClosedGracePeriod, _timeProvider, stopDeadline.Token);
        try
        {
            while (true)
            {
                var snapshot = tasks.Snapshot();
                var all = Task.WhenAll(snapshot);
                if (await Task.WhenAny(all, deadline).ConfigureAwait(false) != all)
                {
                    return;
                }

                await all.ConfigureAwait(false);
                if (tasks.Snapshot().All(task => task.IsCompletedSuccessfully))
                {
                    return;
                }
            }
        }
        finally
        {
            await stopDeadline.CancelAsync().ConfigureAwait(false);
        }
    }

    // Disposed when ServeAsync returns, possibly while a task the grace period abandoned still
    // holds it. Such a task sees Token cancelled (a token stays readable after its source is
    // disposed), so it reaches neither EndAsync's cancel nor the control pipe. Disposal stops the
    // heartbeat sender first, then closes the control pipe, so no heartbeat reaches a disposed
    // cancellation source.
    sealed class ControlSession : IDisposable
    {
        readonly CancellationTokenSource _cancellation;

        public ControlSession(Stream control, BrokerChannelConnector connectChannel,
            IBlockSectionWriter? blockSectionWriter, TimeProvider timeProvider, Action? heartbeatVisited,
            CancellationToken cancellationToken)
        {
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Token = _cancellation.Token;
            ConnectChannel = connectChannel;
            BlockSectionWriter = blockSectionWriter;
            ControlPipe = new HostPipeWriter(control, BrokerDiagnostics.ControlChannel, timeProvider,
                heartbeatsWhenIdle: true, _cancellation);
            Heartbeats = new BrokerHeartbeatSender(timeProvider, heartbeatVisited);
            Heartbeats.Register(ControlPipe);
        }

        public BrokerChannelConnector ConnectChannel { get; }
        public IBlockSectionWriter? BlockSectionWriter { get; }
        public HostPipeWriter ControlPipe { get; }
        public BrokerHeartbeatSender Heartbeats { get; }
        public SessionTasks Tasks { get; } = new();

        /// <summary>Cancelled when the session ends; every request and channel is linked to it.</summary>
        public CancellationToken Token { get; }

        public Task EndAsync()
        {
            return Token.IsCancellationRequested ? Task.CompletedTask : _cancellation.CancelAsync();
        }

        public void Dispose()
        {
            Heartbeats.Dispose();
            ControlPipe.Close();
            _cancellation.Dispose();
        }
    }

    // The session's request and channel tasks. A task is forgotten the moment it completes
    // successfully, so admission costs a constant amount however many requests are pending; a
    // faulted or cancelled one is kept so the drain rethrows it.
    internal sealed class SessionTasks
    {
        readonly Lock _gate = new();
        readonly HashSet<Task> _tasks = [];

        public void Track(Task task)
        {
            lock (_gate)
            {
                _tasks.Add(task);
            }

            // Attached after the add and outside the gate: a task that already completed runs the
            // continuation inline, and it takes the gate itself.
            _ = task.ContinueWith(Forget, CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public Task[] Snapshot()
        {
            lock (_gate)
            {
                return [.. _tasks];
            }
        }

        void Forget(Task completed)
        {
            lock (_gate)
            {
                _tasks.Remove(completed);
            }
        }
    }
}
