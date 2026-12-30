namespace MFTLib.Index;

internal sealed partial class ScanBlock
{
    readonly List<RootBlockRelease> _retiredBlocks = [];

    /// <summary>
    ///     Keeps the release state of every mapping of a replaced lineage until its release
    ///     completes, so disposal can release them even after their last handle was collected.
    ///     Sealing the lineage refuses any later replacement, so the list is complete. The caller
    ///     holds <see cref="ScanContext.StateLock" />.
    /// </summary>
    void RetireBlockLocked(RootBlock replaced)
    {
        _retiredBlocks.RemoveAll(retired => retired.IsReleaseComplete);
        _retiredBlocks.AddRange(replaced.Mapped.Seal());
    }

    /// <summary>
    ///     Releases all retired blocks that were replaced during rescans.
    /// </summary>
    internal async Task ReleaseRetiredAsync()
    {
        var retiredBlocks = _retiredBlocks;
        RootBlockRelease[] retired;
        lock (Context.StateLock)
        {
            retired = [.. retiredBlocks];
            retiredBlocks.Clear();
        }

        foreach (var release in retired)
        {
            await release.DrainAndReleaseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Detaches and returns the current block and clears its published facts. The caller holds
    ///     <see cref="ScanContext.StateLock" />.
    /// </summary>
    internal RootBlock? DetachCurrentLocked()
    {
        var current = CurrentLocked;
        _published = null;
        foreach (var view in Context.ViewsLocked)
        {
            view.Block = null;
        }
        return current;
    }
}
