using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MFTLib;
using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     Runs the production broker host in process and returns a handle whose client is connected to it, so
///     consumer tests volume the real client and the real host over in-memory pipes with no elevation and no
///     child process.
/// </summary>
public static class BrokerTestHarness
{
    /// <summary>
    ///     Starts an in-process broker that serves <paramref name="volumes" />, over an in-memory control
    ///     pipe; every volume pipe the returned process opens is connected in memory by name. The
    ///     host is the real broker host, the client creates real block sections, and each
    ///     scan's records are written through the production row writer and filter. Disposing the handle
    ///     disposes the process, which ends the host's session and waits for it to return, then releases the
    ///     sections.
    /// </summary>
    /// <param name="volumes">The fake volumes the host serves.</param>
    /// <param name="timeProvider">The client's clock, which measures its write and reply timeouts.</param>
    /// <returns>The handle a test passes to <see cref="CreateSession" /> to volume the in-process broker.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="volumes" /> or <paramref name="timeProvider" /> is null.</exception>
    public static InProcessBrokerHandle StartInProcess(ScriptedBrokerVolumes volumes, TimeProvider timeProvider) =>
        StartInProcess(volumes, timeProvider, parseThreadBudget: null);

    // For a scenario that needs a known number of scans admitted at once: the parse-thread budget is also the
    // number of scan slots, and null takes it from the machine's processor count.
    internal static InProcessBrokerHandle StartInProcess(ScriptedBrokerVolumes volumes, TimeProvider timeProvider,
        int? parseThreadBudget)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(timeProvider);
        return Start(CreateHost(volumes, timeProvider, parseThreadBudget), ScriptedBrokerResources.Create(timeProvider),
            new BrokerTestHarnessOptions { TimeProvider = timeProvider }, null, null);
    }

    /// <summary>
    ///     A <see cref="BrokerSession" /> whose launch is <paramref name="launchAsync" />, so a test hands it a
    ///     started in-process broker (or a launch it holds open, fails or delays) instead of
    ///     launching an elevated one. Everything else is the production session: lazy shared launch, sticky end,
    ///     disposal.
    /// </summary>
    /// <param name="launchAsync">
    ///     Called at most once per launch attempt, with a token that only disposal cancels, and returns the started
    ///     in-process broker whose client the session then owns.
    /// </param>
    /// <returns>
    ///     The session. The test disposes it after its indexes, and also retains every launched
    ///     <see cref="InProcessBrokerHandle" /> and disposes it afterward, because the session owns only the
    ///     handle's process and the handle alone releases the shared-memory section resources.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="launchAsync" /> is null.</exception>
    public static BrokerSession CreateSession(Func<CancellationToken, Task<InProcessBrokerHandle>> launchAsync)
    {
        ArgumentNullException.ThrowIfNull(launchAsync);
        return new BrokerSession(async cancellationToken =>
            (await launchAsync(cancellationToken).ConfigureAwait(false)).Process);
    }

    internal static Task RunProgressPumpAsync(HostPipeWriter pipe, ChannelReader<BlockWriteProgress> reader,
        TimeProvider timeProvider, CancellationToken cancellationToken) =>
        JournalBrokerHost.RunProgressPumpAsync(pipe, reader, timeProvider, cancellationToken);

    static JournalBrokerHost CreateHost(ScriptedBrokerVolumes volumes, TimeProvider timeProvider,
        int? parseThreadBudget)
    {
        var queryCursor = volumes.QueryJournalCursor;
        var scan = volumes.ScanVolume;
        var readJournal = volumes.ReadJournal ?? NothingNew;
        var watch = volumes.WatchVolume;
        var queryVolume = volumes.QueryVolume ?? SmallVolume;
        var grow = volumes.GrowUsnJournal;
        return new JournalBrokerHost(new ScriptedVolumeAccess
        {
            CursorQuery = volume => queryCursor(volume).ToProduction(),
            RecordBatches = scan is null ? ScriptedVolumeAccess.UnsupportedScan :
                (volume, parseThreads, reporting, _, _, cancellationToken) =>
                    ConvertScan(scan(new ScriptedScan(volume, parseThreads, reporting, cancellationToken))),
            JournalRead = (volume, since, maximumBufferReads) =>
                ConvertJournal(readJournal(volume, since.ToSynthetic(), maximumBufferReads)),
            JournalWatch = watch is null ? ScriptedVolumeAccess.UnsupportedWatch :
                (volume, since, _, cancellationToken) => ConvertWatch(
                    watch(volume, since.ToSynthetic(), cancellationToken), cancellationToken),
            VolumeInformation = queryVolume,
            JournalGrow = grow is null ? ScriptedVolumeAccess.UnsupportedGrow :
                (volume, maximumSize, allocationDelta, allowAboveMaximumRecommendedSize) => grow(
                    volume,
                    new UsnJournalSettings { MaximumSize = maximumSize, AllocationDelta = allocationDelta },
                    allowAboveMaximumRecommendedSize)
        }, timeProvider, parseThreadBudget);
    }

    static (IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Updated) NothingNew(VolumeKey volume,
        SyntheticJournalCursor since, int maximumBufferReads) => ([], since);

    static IEnumerable<IReadOnlyList<MftRecord>> ConvertScan(
        IEnumerable<IReadOnlyList<SyntheticScanRecord>> batches)
    {
        foreach (var batch in batches)
        {
            yield return [.. batch.Select(record => record.ToProduction())];
        }
    }

    static (UsnJournalEntry[] Entries, UsnJournalCursor Updated) ConvertJournal(
        (IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Updated) result) =>
        (result.Entries.ToProduction(), result.Updated.ToProduction());

    static async IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)> ConvertWatch(
        IAsyncEnumerable<(IReadOnlyList<SyntheticJournalRecord> Entries, SyntheticJournalCursor Cursor)> batches,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (entries, cursor) in batches.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return (entries.ToProduction(), cursor.ToProduction());
        }
    }

    static NtfsVolumeInformation SmallVolume(VolumeKey volume) => new(256 * 1024, 1024);

    // The start MFTLib's own tests use: any host, section writer and client section factory, plus the
    // client's clock, per-pipe connection failures and held host writes, a wrapper around each client end
    // by pipe name, and a wrapper around the host's connector.
    internal static InProcessBrokerHandle Start(JournalBrokerHost host, ScriptedBrokerResources resources,
        BrokerTestHarnessOptions options,
        Func<string, Stream, Stream>? wrapClientStream, Func<BrokerChannelConnector, BrokerChannelConnector>? wrapConnector)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(options);

        host.Hooks.ScanStarting = resources.RecordScan;
        var pipes = new InMemoryBrokerPipes(options, wrapClientStream);
        var (clientControl, hostControl) = pipes.CreatePair(InMemoryBrokerPipes.ControlPipeName);
        BrokerChannelConnector connector = pipes.ConnectAsync;
        connector = wrapConnector?.Invoke(connector) ?? connector;
        var serve = Task.Run(() => host.ServeAsync(hostControl, connector, resources.Writer, CancellationToken.None));
        var exited = serve.ContinueWith(ended => ExitHost(ended, pipes), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var process = new BrokerProcess(new HostLifetimeStream(clientControl, exited), pipes, resources.CreateBlockSection,
            options.TimeProvider);
        return new InProcessBrokerHandle(process, pipes.CloseHostEnds, resources);
    }

    // What an elevated broker process does when its session ends, for any reason: a failed session
    // is recorded in the diagnostics log, which observes the faulted task, and the process exit
    // closes every pipe end it held. The client learns of it only through those pipes, as it does
    // in production.
    static void ExitHost(Task session, InMemoryBrokerPipes pipes)
    {
        if (session.Exception is { } failure)
        {
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel,
                $"Broker session failed: {failure.GetBaseException()}");
        }
        else if (session.IsCanceled)
        {
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "Broker session was cancelled.");
        }

        pipes.CloseHostEnds();
    }
}
