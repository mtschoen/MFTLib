namespace MFTLib.Index;

/// <summary>
///     One root's current state. <see cref="Watch" /> carries the live-watch state. The lawful combinations of
///     <see cref="State" />, <see cref="Block" /> and <see cref="Failure" />:
///     <list type="bullet">
///         <item><description><see cref="RootState.Ready" /> with a block and no failure.</description></item>
///         <item><description><see cref="RootState.Ready" /> with a retained block and a <see cref="RootFailureKind.ProducerFailed" /> or <see cref="RootFailureKind.MftUnavailable" /> failure after a failed rescan or a failed catch-up retry scan during <see cref="FileIndex.OpenAsync" />.</description></item>
///         <item><description><see cref="RootState.Offline" /> with neither.</description></item>
///         <item><description><see cref="RootState.Failed" /> with a failure and no block.</description></item>
///     </list>
/// </summary>
public sealed record RootStatus
{
    /// <summary>Creates a status with the values every root has, whether or not it has a block or a watch.</summary>
    /// <param name="root">The root identity.</param>
    /// <param name="state">Whether the root has a queryable block, is offline, or failed without a block.</param>
    internal RootStatus(RootKey root, RootState state)
    {
        Root = root;
        State = state;
    }

    /// <summary>Identifies the root of this <see cref="FileIndex" />, including when it is failed or offline.</summary>
    public RootKey Root { get; init => field = value.Validated(); }

    /// <summary>
    ///     The containing volume's full reported serial, all 64 bits, or null before volume facts are read or when the platform
    ///     reports none (including Linux roots, network shares, unlettered mounts, unavailable volumes and dump sources).
    ///     A blockless root rejected as absent at open reports null; a directory view attached to its volume's block
    ///     retains its resolved serial while <see cref="RootState.Offline" /> because its directory row is absent from that
    ///     block, whether on its first status or later. A reported zero is null; no substitute identity is generated.
    /// </summary>
    public ulong? VolumeSerial { get; init; }

    /// <summary>
    ///     The lettered volume under this root: the same <see cref="VolumeKey" /> that <see cref="WatchStateChange.Volume" />
    ///     publishes for this root, so a consumer reads it here instead of keeping a map filled from those events.
    ///     It is fixed when the index opens and unchanged by rescans, watch changes and replacement publication. A directory
    ///     view attached to its volume's block retains its volume while <see cref="RootState.Offline" /> because its
    ///     directory is absent from that block, including at open. It is null for a blockless root rejected as absent at
    ///     open (which never reached selection), for a root with no lettered volume (Linux roots, network shares,
    ///     unlettered mounts) and for dump sources, none of which can raise a watch state change.
    /// </summary>
    public VolumeKey? Volume { get; init; }

    /// <summary>Whether the root has a queryable block, is offline, or failed without a block. Capacity exhaustion is reported independently by <see cref="RootBlockStatus.IsCapacityExhausted" />.</summary>
    public RootState State { get; init; }

    /// <summary>
    ///     Why this root failed; null unless it did. Non-null while the root is
    ///     <see cref="RootState.Failed" />, and while a <see cref="RootState.Ready" /> root retains its previous
    ///     block after a failed <see cref="FileIndex.RescanAsync" /> or a failed catch-up
    ///     retry scan during <see cref="FileIndex.OpenAsync" />. A retained-block failure carries
    ///     <see cref="RootFailureKind.ProducerFailed" /> or <see cref="RootFailureKind.MftUnavailable" />.
    ///     A successful scan publication clears it. A failed rescan of a cache-declined root moves it to
    ///     the actual scan attempt's kind (<see cref="RootFailureKind.ProducerFailed" /> or
    ///     <see cref="RootFailureKind.MftUnavailable" />), because the scan itself is now what failed.
    ///     An <see cref="RootState.Offline" /> root has none.
    /// </summary>
    public RootFailure? Failure { get; init; }

    /// <summary>The block behind this status; null unless <see cref="State" /> is <see cref="RootState.Ready" />.</summary>
    public RootBlockStatus? Block { get; init; }

    /// <summary>This root's watch capability and retained state, even when no watch is running. Never null.</summary>
    public RootWatchStatus Watch { get; init; } = new();

    /// <summary>
    ///     The producer selected at open and fixed for the index's life; null only for a root that was
    ///     <see cref="RootState.Offline" /> at open, which never reached selection. A failed MFT scan does not change it.
    /// </summary>
    public ProducerKind? Producer { get; init; }

    /// <summary>
    ///     Why the MFT could not be used, or null. Set from the volume facts when <see cref="ProducerSelection.Automatic" />
    ///     walked or <see cref="ProducerSelection.MftOnly" /> found the root ineligible, and from the last scan attempt
    ///     when a broker launch or elevation failed. A successful MFT publication clears it. It is the reason the MFT
    ///     was not used, not a record that the producer ran and failed: that is <see cref="RootFailureKind.ProducerFailed" />.
    ///     It is null when the volume is eligible but the root's own path rules an MFT view out (a link to a folder whose
    ///     name Windows normalization rewrites): <see cref="FileIndexOptions.Diagnostics" /> says so at open, and an
    ///     <see cref="ProducerSelection.MftOnly" /> root says why in <see cref="RootFailure.Message" />.
    /// </summary>
    public MftUnavailableReason? MftUnavailable { get; init; }
}
