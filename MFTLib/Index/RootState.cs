namespace MFTLib.Index;

/// <summary>
///     Whether a root has a queryable block. <see cref="Ready" /> includes blocks with exhausted
///     capacity, reported independently by <see cref="RootBlockStatus.IsCapacityExhausted" />.
///     <see cref="Offline" /> means the root has no block because it was unavailable at open, or because a directory root's
///     directory is absent from its volume's block; <see cref="Failed" />
///     means its producer (MFT or directory walk) failed, the MFT could not serve it, a cache-only
///     open found no usable block or one built for another identity, or its cache slot was in use,
///     distinguished by <see cref="RootFailure.Kind" />.
///     No handles are minted for an offline or failed root.
/// </summary>
public enum RootState
{
    /// <summary>The root has a valid block and answers queries; its watch may still be failing independently.</summary>
    Ready,

    /// <summary>The root has no block: it was unavailable when the index opened, or a directory root's directory is absent from its volume's block and a later journal batch can bring it back.</summary>
    Offline,

    /// <summary>
    ///     The root has no block because it failed: its producer (MFT or directory walk) failed, the MFT
    ///     could not serve it, a cache-only open found no usable cache block or one built for another
    ///     identity (cache tag or scan shape), or the cache block's owner lock could not be acquired.
    ///     <see cref="RootStatus.Failure" /> says which and carries the detail.
    /// </summary>
    Failed
}
