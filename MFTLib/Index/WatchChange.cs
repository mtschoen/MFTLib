namespace MFTLib.Index;

/// <summary>
///     One event of a root's watch, as <see cref="FileIndex.WatchChanged" /> delivers it: a change of the
///     watch's state or catch-up fraction, a fault, or a combination. <see cref="Watch" /> is the same <see cref="RootWatchStatus" /> a
///     consumer reads from <see cref="RootStatus.Watch" />, captured at the event. Its
///     <see cref="RootWatchStatus.Version" /> increases with every event of that root, independently of
///     every other root, so of two snapshots of one root the one with the larger version is the later.
///     <see cref="Fault" /> is the fault the event reports, when there is one. A watch fault that moves the
///     root to <see cref="WatchState.Faulted" /> or <see cref="WatchState.Recovering" />, a lost catch-up, a
///     failed recovery, and a rescan whose replacement watch could not start carry the resulting state and
///     the fault together. A <see cref="WatchFaultKind.Subscriber" /> or
///     <see cref="WatchFaultKind.CapacityExhausted" /> fault leaves <see cref="RootWatchStatus.State" /> as it
///     was. <see cref="Fault" /> is null for a change a consumer's own call made, such as a start, a stop, a
///     rescan, or a start whose source threw, and for a watch catching up.
/// </summary>
public sealed record WatchChange
{
    /// <summary>Creates a report of one root's watch event.</summary>
    /// <param name="root">The root of the view the event is delivered to.</param>
    /// <param name="watch">The root's watch status after the event.</param>
    /// <param name="fault">The fault the event reports, or null.</param>
    internal WatchChange(RootKey root, RootWatchStatus watch, WatchFault? fault)
    {
        Root = root;
        Watch = watch;
        Fault = fault;
    }

    /// <summary>
    ///     The root of the index that raised the event, equal to its <see cref="RootStatus.Root" />; default keys are
    ///     rejected. Indices sharing one volume's watch each receive their own root. The volume under it is
    ///     <see cref="RootStatus.Volume" />.
    /// </summary>
    public RootKey Root { get; init => field = value.Validated(); }

    /// <summary>The root's <see cref="RootStatus.Watch" /> after the event.</summary>
    public RootWatchStatus Watch { get; init; }

    /// <summary>The fault the event reports, or null when there is none.</summary>
    public WatchFault? Fault { get; init; }
}
