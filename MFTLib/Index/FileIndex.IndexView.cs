namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed record VolumeScanCreation(ResolvedRoot Resolved, FileIndexOptions Options,
        string CacheDirectoryPath, IndexHooks Hooks);

    /// <summary>
    ///     One admitted watch request, stored in its scan's request map and compared by reference only: each
    ///     admission after a withdrawal is a new object, so a start's cancellation cleanup withdraws the view's
    ///     request only while it is still the one that start admitted, no sibling start remains on it and none has
    ///     settled on it.
    /// </summary>
    internal sealed class WatchRequest
    {
        /// <summary>
        ///     The attempt and caller token each start still pending on this request waits with, one entry per start.
        /// </summary>
        internal List<VolumeScan.PendingStart> PendingStarts { get; } = [];

        /// <summary>
        ///     Whether any start on this request ended other than by cancellation, a failed or refused one included.
        ///     Never cleared: from then on a cancelled start leaves the request alone, and only a stop, the view's
        ///     disposal or a rescan that publishes a block that cannot be watched withdraws it.
        /// </summary>
        internal bool HasSettledStart { get; set; }
    }

    internal sealed partial class IndexView(FileIndex index, ResolvedRoot resolved)
    {
        FileIndex Index { get; } = index;
        ResolvedRoot _resolved = resolved;
        internal ResolvedRoot Resolved
        {
            get => _resolved;
            set
            {
                _resolved = value;
                MatchableRootDirectoryPath = ComputeMatchableRootDirectoryPath(value);
                FoldedRootDirectoryPath = MftDumpPaths.Fold(value.RenderedDirectory);
            }
        }
        // Assigned during OpenAsync, before the index can escape to a consumer. Publish/acquire
        // access also makes the binding explicit to callbacks from the creating scan.
        VolumeScan? _scan;
        internal VolumeScan Scan
        {
            get => Volatile.Read(ref _scan) ?? throw new InvalidOperationException("The view has not attached to a scan.");
            set
            {
                _registryDetached = 0;
                Volatile.Write(ref _scan, value);
            }
        }
        internal RootBlock? Block { get; set; }
        internal ViewBorrows Borrows { get; } = new();
        internal FileIndexOptions Options => Index._options;
        internal VolumeScanRegistry Registry => Options.ScanRegistry ?? VolumeScanRegistry.Process;
        /// <summary>This view's own decline at open, which status reports in place of the scan's state.</summary>
        internal RootFailure? OpenFailure { get; set; }
        // StateLock protects publication to the consumer as well as block publication. A failed
        // open can later read a sibling's settle, so its retry mappings must retain handle lifetime.
        internal bool OpenCompleted { get; private set; }
        internal void CompleteOpenLocked() => OpenCompleted = true;
        internal Task? WithdrawalDrain { get; set; }
        /// <summary>
        ///     The generation of the watch this view's last-request stop drains, whose late subscriber fault that
        ///     stop returns although the request is already withdrawn. Generations are never reused, so a value
        ///     left behind matches no later watch. Guarded by the scan's state lock.
        /// </summary>
        internal long? StopDrainGeneration { get; set; }
        internal Exception? OutstandingFault { get; set; }
        internal long? OutstandingFaultGeneration { get; set; }
        /// <summary>
        ///     The last watch generation whose subscriber fault this view was told of. Kept here rather than on the
        ///     watch, which outlives a disposed view and must not hold it. Guarded by the scan's state lock.
        /// </summary>
        internal long? AnnouncedSubscriberFaultGeneration { get; set; }
        bool _isDisposed;
        internal bool IsDisposed => Volatile.Read(ref _isDisposed);
        internal void MarkDisposedLocked() => Volatile.Write(ref _isDisposed, true);
        internal CancellationToken DisposalToken => Index.DisposalToken;
        Lock StateLock => Scan.StateLock;
        internal RootKey Root => Resolved.Root;
        internal RootKind Kind => Resolved.Kind;
        internal string RootDirectory => Resolved.RenderedDirectory;
        internal string? MatchableRootDirectoryPath { get; private set; } = ComputeMatchableRootDirectoryPath(resolved);
        internal string FoldedRootDirectoryPath { get; private set; } = MftDumpPaths.Fold(resolved.RenderedDirectory);

        static string? ComputeMatchableRootDirectoryPath(ResolvedRoot root) =>
            root.Kind.ToMatchablePrefix(root.Kind.NormalizeRoot(root.RenderedDirectory));

        internal RootBlock BindBlock(MappedBlock mapped)
        {
            var view = IsDirectoryViewOfVolume()
                ? ViewRoot.ForDirectory(Resolved.RenderedDirectory, Kind, Resolved.RenderRootDirectory)
                : null;
            var block = new RootBlock(Root, mapped, Borrows, Resolved.RenderRootDirectory,
                Resolved.Kind, view);
            view?.Resolve(block, Scan.ClosingToken);
            return block;
        }

        bool IsDirectoryViewOfVolume()
        {
            if (!Resolved.Kind.IsLiveVolume || Root.IsVolume ||
                Resolved.VolumeRootDirectory is not { } volumeRoot)
            {
                return false;
            }

            return !string.Equals(Kind.ToMatchablePrefix(RootDirectory), Kind.ToMatchablePrefix(volumeRoot),
                Kind.Comparison);
        }
    }
}
