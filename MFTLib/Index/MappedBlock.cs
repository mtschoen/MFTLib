using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     I6 Mapping: one block lineage, shared by every view's RootBlock. It publishes one
///     <see cref="BlockMapping" /> at a time as <see cref="Current" />, so a single volatile store moves every view
///     onto a replacement mapping while handle identity, <see cref="ProducerKind" /> and
///     <see cref="ReportedCycles" /> stay with the lineage. A rescan starts a new lineage. Scan teardown, retirement
///     draining or finalization releases its mappings; closing an individual view never releases them.
/// </summary>
/// <remarks>
///     A mapping that <see cref="Replace" /> retired is released once nothing reaches it. An unborrowed
///     <see cref="FileEntry" /> read can still be inside it and takes no count that a release could wait for, so the
///     lineage keeps the retired mapping's release state only: every reader holds the <see cref="BlockMapping" />
///     itself, and the garbage collector is what proves that none does. The mapping's finalizer then unmaps it and
///     deletes its file, when its release has a scheduled delete. Releasing the lineage releases whatever is left.
/// </remarks>
sealed class MappedBlock
{
    /// <summary>Guards the retirement lists, <see cref="_isSealed" /> and replacement of <see cref="_current" />.</summary>
    readonly Lock _gate = new();

    /// <summary>
    ///     The release state of every replaced mapping whose release has not completed. Never the mapping: a reference
    ///     from here would keep it mapped for as long as the lineage lives.
    /// </summary>
    readonly List<RootBlockRelease> _retired = [];

    /// <summary>The retired mappings <see cref="ReportRetiredMemory" /> has yet to report.</summary>
    readonly List<RootBlockRelease> _unreported = [];

    BlockMapping _current;

    /// <summary>Set when the lineage's mappings are handed to a release; no replacement is published after it.</summary>
    bool _isSealed;

    internal MappedBlock(BlockFile block)
    {
        _current = new BlockMapping(block);
        ProducerKind = block.Header.ProducerKind;
    }

    /// <summary>
    ///     The mapping a reader admitted now reads. Read once per operation and held for its length: a reader that keeps
    ///     only the <see cref="BlockMapping.Block" /> can have it unmapped under it once a replacement is published.
    /// </summary>
    internal BlockMapping Current => Volatile.Read(ref _current);

    /// <summary>The current mapping's block, for a caller that holds the write gate or the state lock, where it cannot move.</summary>
    internal BlockFile Block => Current.Block;

    /// <summary>The current mapping's release state.</summary>
    internal RootBlockRelease ReleaseState => Current.ReleaseState;

    internal ProducerKind ProducerKind { get; }
    internal ReportedReasonCycles ReportedCycles { get; } = new();

    /// <summary>The lineage's memory of changes it could not store; a rescan's new lineage starts clean.</summary>
    internal LineageCapacity Capacity { get; } = new();

    internal LineageHooks Hooks { get; } = new();

    /// <summary>Per-instance test hooks for this lineage.</summary>
    internal sealed class LineageHooks
    {
        /// <summary>Invoked by <see cref="TryTakeBorrow" /> after it counted a borrow, before it rechecks the current mapping.</summary>
        internal Action? _borrowCounted;
    }

    /// <summary>True from the moment the current mapping's release begins, which is the lineage's release.</summary>
    internal bool IsReleased => Current.IsReleased;

    /// <summary>
    ///     Trims the current mapping's pages (<see cref="BlockFile.TryReleaseResidentPages()" />) without a borrow: the block's
    ///     own access scope makes a racing disposal wait for the call or skip it. Holding the mapping keeps a growth that
    ///     retires it meanwhile from leaving that wait to the finalizer thread. Inlined, so a caller compiled optimized
    ///     ends the mapping's life where this does.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryReleaseResidentPages()
    {
        var mapping = Current;
        var trimmed = mapping.Block.TryReleaseResidentPages();
        GC.KeepAlive(mapping);
        return trimmed;
    }

    /// <summary>
    ///     Counts one reader on the current mapping and pins it. A reader that raced a replacement retries on the
    ///     mapping that replaced it, so a borrow admitted after the store reads the replacement; false only when the
    ///     current mapping's release has begun.
    /// </summary>
    internal bool TryTakeBorrow([NotNullWhen(true)] out BlockMapping? mapping)
    {
        while (true)
        {
            var candidate = Current;
            var taken = candidate.ReleaseState.TryTakeBorrow();
            Hooks._borrowCounted?.Invoke();
            if (ReferenceEquals(candidate, Current))
            {
                mapping = taken ? candidate : null;
                return taken;
            }

            if (taken)
            {
                candidate.ReleaseState.ReturnBorrow();
            }
        }
    }

    /// <summary>
    ///     Publishes <paramref name="replacement" /> as the lineage's current mapping in one volatile store and
    ///     retires the mapping it replaces, which stays mapped while anything holds it. Readers that pinned
    ///     the retired mapping finish on it. The caller holds the write gate, so no writer is on the retired mapping, and
    ///     calls <see cref="ReportRetiredMemory" /> once it has released the gate.
    /// </summary>
    /// <returns>The retired mapping's release state, for its caller to schedule the deletion of a renamed-aside file on.</returns>
    /// <exception cref="ObjectDisposedException">The lineage has been handed to a release.</exception>
    internal RootBlockRelease Replace(BlockFile replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isSealed || _current.IsReleased, this);
            var retired = _current.ReleaseState;
            _retired.RemoveAll(release => release.IsReleaseComplete);
            _retired.Add(retired);
            _unreported.Add(retired);
            Volatile.Write(ref _current, new BlockMapping(replacement));
            return retired;
        }
    }

    /// <summary>
    ///     Reports the size of every mapping retired since the last call to the garbage collector, which sees only the few
    ///     managed bytes of each and would otherwise have no reason to look for the last reader. It can start a
    ///     collection, so the caller holds no gate or lock.
    /// </summary>
    internal void ReportRetiredMemory()
    {
        RootBlockRelease[] retired;
        lock (_gate)
        {
            if (_unreported.Count == 0)
            {
                return;
            }

            retired = [.. _unreported];
            _unreported.Clear();
        }

        foreach (var release in retired)
        {
            release.AddMemoryPressure();
        }
    }

    /// <summary>The bytes of every retired mapping not released yet, which stay mapped and on disk until it is.</summary>
    internal long RetiredBytes
    {
        get
        {
            lock (_gate)
            {
                return _retired.Where(release => !release.IsReleaseComplete).Sum(release => release.MappedBytes);
            }
        }
    }

    /// <summary>
    ///     Hands every mapping of the lineage to a release: the retired ones first, then the current one. No
    ///     replacement is published afterwards, so the list is complete.
    /// </summary>
    internal RootBlockRelease[] Seal()
    {
        lock (_gate)
        {
            _isSealed = true;
            return [.. _retired, _current.ReleaseState];
        }
    }

    /// <summary>
    ///     Releases every mapping of the lineage without waiting, for a lineage no reader was ever admitted to.
    /// </summary>
    internal void ReleaseUnborrowed()
    {
        foreach (var release in Seal())
        {
            release.ReleaseUnborrowed();
        }
    }

    /// <summary>
    ///     Releases every mapping of the lineage, waiting for each one's borrows to drain before unmapping it.
    ///     Returns once all of them are unmapped.
    /// </summary>
    internal async ValueTask DrainAndReleaseAsync()
    {
        foreach (var release in Seal())
        {
            await release.DrainAndReleaseAsync().ConfigureAwait(false);
        }
    }
}
