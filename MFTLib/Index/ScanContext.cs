using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

/// <summary>
///     What every part of one <see cref="VolumeScan" /> shares: its inputs, its three locks, its closing signal and
///     its attached views, with the fan-out of diagnostics and scan progress to them.
/// </summary>
[SuppressMessage("Design", "CA1001",
    Justification = "The closing source is never disposed: operations racing a completed teardown still read " +
                    "its token. A CancellationTokenSource holds no kernel handle unless its WaitHandle is read, " +
                    "which nothing here does.")]
internal sealed partial class ScanContext
{
    internal ScanContext(VolumeScanCreation creation)
    {
        // A sibling can outlive the creating view, whose callbacks are read only through its attached view.
        Options = creation.Options with { Diagnostics = null, ScanProgress = null };
        Hooks = creation.Hooks;
        Resolved = creation.Resolved;
        Diagnostics = CreateDiagnosticsSink(this);
    }

    internal Lock StateLock { get; } = new();
    internal FileIndexOptions Options { get; }

    internal BlockStore Store => Options.BlockStore;

    internal IDirectorySource DirectorySource =>
        Options.DirectorySource ?? FileSystemDirectorySource.Instance;

    internal IndexHooks Hooks { get; }
    // Like the gates, this source stays readable by operations racing completed teardown.
    readonly CancellationTokenSource _closing = new();
    internal CancellationToken ClosingToken => _closing.Token;
    bool _isClosing;
    internal bool IsClosing => Volatile.Read(ref _isClosing);
    internal void MarkClosingLocked() => Volatile.Write(ref _isClosing, true);
    internal IIndexWatchSource? WatchSourceOrNull => Options.MftSource?.WatchSource;

    /// <summary>
    ///     The registered scan's volume root, or a private scan's own root. Automatic fallback
    ///     detaches the view and creates a private walk scan; this owner's resolution is immutable.
    /// </summary>
    internal ResolvedRoot Resolved { get; }

    /// <summary>
    ///     The scan's resolved root: the root the options named for a private scan, or the volume's block root
    ///     for a keyed scan. Each directory view keeps its own root, which <see cref="RootStatus.Root" /> reports.
    /// </summary>
    internal RootKey Root => Resolved.Root;

    /// <summary>
    ///     The key the block header stores and the cache file is named for: the volume for an MFT block, whatever the
    ///     view's root, so every view of a volume shares one block; the root itself for a walk.
    /// </summary>
    internal RootKey BlockRoot => Resolved.BlockRoot;

    /// <summary>
    ///     True when this root is read from the MFT block of <paramref name="volume" />: a volume root, or a directory
    ///     view of it. Journal records are addressed by volume, so a view receives its volume's batches.
    /// </summary>
    internal bool ServesVolume(VolumeKey volume) =>
        Resolved is { Kind.IsLiveVolume: true, Volume: { } own } && own == volume;

    /// <summary>The lettered volume the MFT is read from; walks and unlettered roots have none.</summary>
    internal VolumeKey Volume => Resolved.Volume
        ?? throw new InvalidOperationException($"Root {Root} has no lettered volume.");

    /// <summary>Serializes start and rescan for this volume. Never taken under the state lock.</summary>
    internal SemaphoreSlim LifecycleGate { get; } = new(1, 1);

    /// <summary>
    ///     Serializes this volume's batch application against the commit of this volume's block.
    ///     Never taken under the state lock.
    /// </summary>
    internal SemaphoreSlim WriteGate { get; } = new(1, 1);

    // I3 Views list: membership changes under StateLock. Attaches to a published mapping
    // also take WriteGate, ordering binding refresh against journal batches.
    readonly List<IndexView> _views = [];

    /// <summary>The attached views themselves, readable only while <see cref="StateLock" /> is held.</summary>
    internal IReadOnlyList<IndexView> ViewsLocked => _views;

    internal IndexView[] ViewsSnapshot()
    {
        lock (StateLock)
        {
            return [.. _views];
        }
    }

    internal void ForEachView(Action<IndexView> action)
    {
        foreach (var view in ViewsSnapshot())
        {
            action(view);
        }
    }

    internal void AddViewLocked(IndexView view) => _views.Add(view);

    internal void RemoveView(IndexView view)
    {
        lock (StateLock)
        {
            _views.Remove(view);
        }
    }

    internal bool AnyOpenCompletedLocked() => _views.Exists(view => view.OpenCompleted);

    internal void ThrowIfClosing(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsClosing)
        {
            throw new OperationCanceledException("The scan is closing.", ClosingToken);
        }
    }

    internal Task CancelClosingAsync() => _closing.CancelAsync();
}
