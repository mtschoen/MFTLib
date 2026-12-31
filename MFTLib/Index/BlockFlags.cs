namespace MFTLib.Index;

/// <summary>Header state: <see cref="Complete" /> is written last, after everything else is flushed; absent completion requires discard and rescan. <see cref="CapacityExhausted" /> means a change could not be stored, even by growing the block.</summary>
[Flags]
enum BlockFlags : uint
{
    /// <summary>No header-level state is set.</summary>
    None = 0,
    /// <summary>Set once writing completes and, for a block that is flushed, once the rest of it has been; a block without it is discarded.</summary>
    Complete = 1,
    /// <summary>
    ///     A producer write did not fit at the region clamps, or a journal change was skipped because no growth could
    ///     store it; the block's inventory is incomplete until a rescan rebuilds it. A full region alone never sets it.
    /// </summary>
    CapacityExhausted = 2,
    /// <summary>
    ///     The producer wrote a row for every name of every file, so a name without a row is a name the file did not
    ///     have, and <see cref="JournalMutator" /> applies a hard-link record by whether its name has a row. Set at creation.
    /// </summary>
    HoldsEveryName = 4
}
