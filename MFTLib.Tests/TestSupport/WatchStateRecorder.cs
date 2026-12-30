using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Records every <see cref="FileIndex.WatchChanged" /> event of one or more indices in the single
///     order their handlers ran, so a test can assert what changed and which fault each event carried.
///     Waits are settled by this recorder's own handlers, so a completed wait proves the recorder
///     has seen the event, never by polling.
/// </summary>
sealed class WatchStateRecorder
{
    readonly Lock _gate = new();
    readonly List<WatchChange> _events = [];
    readonly List<(Func<WatchChange, bool> Match, TaskCompletionSource<WatchChange> Completion)> _waiters = [];

    public WatchStateRecorder(params FileIndex[] indices)
        : this((IEnumerable<FileIndex>)indices)
    {
    }

    public WatchStateRecorder(IEnumerable<FileIndex> indices)
    {
        foreach (var index in indices)
        {
            index.WatchChanged += Record;
        }
    }

    /// <summary>
    ///     Completes once <paramref name="index" />'s handlers have been given its <see cref="WatchState.CaughtUp" />
    ///     event. Call it before the watch starts. <see cref="FileIndex.WaitForCatchUpAsync" /> can return before that
    ///     event is delivered, so a handler subscribed after the wait can still receive it.
    /// </summary>
    public static Task<WatchChange> CaughtUpDeliveredAsync(FileIndex index, char driveLetter) =>
        new WatchStateRecorder(index).WaitForStateAsync(driveLetter, change => change.Watch.State == WatchState.CaughtUp);

    /// <summary>Every recorded event, in order.</summary>
    public IReadOnlyList<WatchChange> Events
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    /// <summary>The root's recorded events, in order.</summary>
    public IReadOnlyList<WatchChange> StatesFor(char driveLetter) =>
        [.. Events.Where(change => change.Root == new VolumeKey(driveLetter))];

    /// <summary>The faults the root's recorded events carried, in order.</summary>
    public IReadOnlyList<WatchFault> FaultsFor(char driveLetter) =>
        [.. StatesFor(driveLetter).Select(change => change.Fault).OfType<WatchFault>()];

    /// <summary>Completes with the first event of the root, recorded or future, that <paramref name="match" /> accepts.</summary>
    public Task<WatchChange> WaitForStateAsync(char driveLetter, Func<WatchChange, bool> match) =>
        WaitForAsync(change => change.Root == new VolumeKey(driveLetter) && match(change));

    /// <summary>Completes with the first fault of <paramref name="kind" /> on the root that this recorder has seen.</summary>
    public async Task<WatchFault> WaitForFaultAsync(WatchFaultKind kind, char driveLetter) =>
        (await WaitForStateAsync(driveLetter, change => change.Fault?.Kind == kind)).Fault!;

    /// <summary>
    ///     Completes with the first event, recorded or future, that <paramref name="match" /> accepts, whichever
    ///     root it names. For a recorder of one view, whose root may be a directory.
    /// </summary>
    public Task<WatchChange> WaitForStateAsync(Func<WatchChange, bool> match) => WaitForAsync(match);

    Task<WatchChange> WaitForAsync(Func<WatchChange, bool> match)
    {
        lock (_gate)
        {
            if (_events.FirstOrDefault(match) is { } recorded)
            {
                return Task.FromResult(recorded);
            }

            var completion = new TaskCompletionSource<WatchChange>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, completion));
            return completion.Task;
        }
    }

    void Record(WatchChange change)
    {
        List<TaskCompletionSource<WatchChange>> matched = [];
        lock (_gate)
        {
            _events.Add(change);
            for (var index = _waiters.Count - 1; index >= 0; index--)
            {
                if (_waiters[index].Match(change))
                {
                    matched.Add(_waiters[index].Completion);
                    _waiters.RemoveAt(index);
                }
            }
        }

        foreach (var completion in matched)
        {
            completion.TrySetResult(change);
        }
    }
}
