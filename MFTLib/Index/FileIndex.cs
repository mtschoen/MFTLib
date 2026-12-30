namespace MFTLib.Index;

/// <summary>
///     The client surface over one mapped root block. Opening picks a producer for the configured
///     root from its volume facts, warm-starts from a valid block or cold-scans, and publishes the block. A rescan
///     writes a new block beside the old one and swaps it in; handles minted from the old
///     block keep it mapped until they are collected, so a held handle never dangles across a rescan.
/// </summary>
public sealed partial class FileIndex : IAsyncDisposable
{
    internal readonly FileIndexOptions _options;

    /// <summary>
    ///     The runtime for this index's configured root, created with the index and kept until it is disposed.
    /// </summary>
    readonly IndexView _view;

    readonly IndexQueries _queries;
    readonly IndexInlineContent _inlineContent;

    /// <summary>
    ///     Cancelled by <see cref="DisposeAsync" /> before it waits for anything. Every query's
    ///     effective token is linked to this one, so a scan in flight is told to stop rather than
    ///     holding disposal open for the rest of a whole-root pass. Every rescan's token is linked
    ///     to it as well. Deliberately not disposed, for the same reason as the runtime's gates: a
    ///     query that raced the disposal still reads this token, and a disposed source would
    ///     answer it with an exception naming the source rather than the index.
    /// </summary>
    readonly CancellationTokenSource _disposalCancellation = new();

    /// <summary>
    ///     The signal that stops the queries in flight when this index is disposed. A query's
    ///     effective token is this one, or this one linked with the caller's own.
    /// </summary>
    internal CancellationToken DisposalToken => _disposalCancellation.Token;

    /// <summary>
    ///     Guards the root's runtime state, and is the one step
    ///     that publishes a block: a commit of the root's block and the
    ///     retirement of the replaced block happen under it, so a reader (<see cref="Status" />,
    ///     <see cref="CurrentBlock" />) never observes a partial swap. It is innermost in the
    ///     lock order (see <see cref="VolumeScan" />) and never held across an <c>await</c>.
    /// </summary>
    internal Lock StateLock => _view.Scan.Context.StateLock;

    internal bool IsDisposed => _view.IsDisposed;

    /// <summary>
    ///     How many scans of the root in a row may lose their journal catch-up before a scan
    ///     operation stops rescanning the root by itself.
    /// </summary>
    internal const int LostCatchUpRecoveryLimit = 3;

    FileIndex(FileIndexOptions options, ResolvedRoot resolved, string cacheDirectoryPath, IndexHooks hooks)
    {
        _options = options;
        CacheDirectoryPath = cacheDirectoryPath;
        Hooks = hooks;
        _view = new IndexView(this, resolved);
        _queries = new IndexQueries(this, _view);
        _inlineContent = new IndexInlineContent(this, options);
        var key = resolved.IsPresent
            ? VolumeScanKey.For(resolved, options, cacheDirectoryPath)
            : null;
        var scanRoot = key is null ? resolved : resolved with
        {
            Root = resolved.BlockRoot,
            RootDirectory = resolved.RenderRootDirectory
        };
        var creation = new VolumeScanCreation(scanRoot, options, cacheDirectoryPath, hooks);
        _view.Scan = key is { } shareKey
            ? _view.Registry.Attach(shareKey, previous => new VolumeScan(creation, shareKey, previous))
            : new VolumeScan(creation);
    }

    internal RootKey RootKey => _view.Root;

    internal RootKind Kind => _view.Kind;

    /// <summary>The normalized host path of the root: the volume root, the directory, or a dump's virtual root.</summary>
    internal string RootDirectory => _view.RootDirectory;

    internal string? MatchableRootDirectoryPath => _view.MatchableRootDirectoryPath;

    internal string FoldedRootDirectoryPath => _view.FoldedRootDirectoryPath;

    internal void ThrowIfDisposed()
    {
        lock (StateLock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
        }
    }

    /// <summary>
    ///     The explicitly configured cache directory, or empty for <see cref="CacheMode.Disabled" /> and dump opens.
    /// </summary>
    internal string CacheDirectoryPath { get; }

    /// <summary>
    ///     Recomputed from the block header on every read, so it reflects the latest mutation.
    /// </summary>
    public RootStatus Status
    {
        get
        {
            Hooks.RootsReadBeforeLock?.Invoke();
            lock (StateLock)
            {
                // Checked under the lock: disposal sets the flag under it before it unpublishes
                // the block, so a read that sees the flag clear sees the block still published.
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                return _view.Scan.DescribeLocked(_view);
            }
        }
    }

    internal RootBlock? CurrentBlock
    {
        get
        {
            lock (StateLock)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                return _view.OpenFailure is null ? _view.Block : null;
            }
        }
    }

    /// <summary>
    ///     Opens an index over the configured root, adopting a valid cached block or
    ///     producing a fresh one. A missing root settles as <see cref="RootState.Offline" />, and an
    ///     operational scan failure settles as <see cref="RootState.Failed" /> in <see cref="Status" />
    ///     without failing the open, for both MFT and walk producers; this includes
    ///     <see cref="ProducerSelection.MftOnly" /> over a root the MFT cannot serve. Argument validation
    ///     performed before production throws. Caller cancellation fails the open and releases any adopted block.
    ///     <para>
    ///         A <see cref="FileIndexOptions.CacheDirectory" /> that cannot be created or secured (a file in the way,
    ///         access refused, a missing drive, read-only media, a path too long for the file system, protection that
    ///         cannot be applied) does not throw. Nothing in it is read or written: <see cref="CacheMode.Persistent" /> scans into
    ///         a private block (<see cref="CacheLocation.PrivateFallback" />), and <see cref="CacheMode.ExistingOnly" />
    ///         settles the root <see cref="RootFailureKind.CacheDirectoryUnusable" /> with the reason in
    ///         <see cref="RootFailure.Message" />. <see cref="FileIndex.RescanAsync" /> tries the directory again.
    ///     </para>
    /// </summary>
    /// <param name="options">The root to index and the cache, progress and producer settings.</param>
    /// <param name="cancellationToken">
    ///     Cancels the open. Any adopted block is released before the cancellation is thrown.
    /// </param>
    /// <returns>The opened index, which the caller disposes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="options" /> specifies an undefined <see cref="FileIndexOptions.Producer" />, or an undefined
    ///     <see cref="FileIndexOptions.CacheMode" /> for a non-dump source.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     Cache configuration is missing, <see cref="FileIndexOptions.CacheDirectory" /> is too long to be made
    ///     into a full path, dump options are invalid (including <see cref="ProducerSelection.WalkOnly" />
    ///     and any explicit <see cref="FileIndexOptions.CacheMode" />), <see cref="FileIndexOptions.DirectoryWalk" /> is
    ///     null or invalid, or <see cref="FileIndexOptions.Root" /> is null or invalid.
    /// </exception>
    /// <exception cref="InvalidDataException">
    ///     For a directory root on an NTFS volume, resolving the directory against a warm-started or shared cached
    ///     block read a corrupt name entry or corrupt posting data. The open cleans up and disposes the index before
    ///     throwing; clearing the cached block via <see cref="CacheDirectory" /> (<c>DeleteCached</c>)
    ///     or reopening with <see cref="CacheMode.Disabled" /> recovers.
    /// </exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the open finished.</exception>
    public static Task<FileIndex> OpenAsync(FileIndexOptions options,
        CancellationToken cancellationToken) =>
        OpenWithHooksAsync(options, new IndexHooks(), cancellationToken);

    /// <summary>
    ///     Opens an index with the supplied per-index hooks, invoking open-time dependencies before returning.
    /// </summary>
    internal static async Task<FileIndex> OpenWithHooksAsync(FileIndexOptions options,
        IndexHooks hooks, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        var prepared = RootKind.PrepareOpenOptions(options);
        options = prepared.Options;
        var resolved = RootResolution.Resolve(prepared);
        var cacheDirectoryPath = string.Empty;
        if (options.CacheMode != CacheMode.Disabled)
        {
            var suppliedCacheDirectory = options.CacheDirectory;
            if (string.IsNullOrWhiteSpace(suppliedCacheDirectory))
            {
                throw new ArgumentException(
                    "Set FileIndexOptions.CacheDirectory or set FileIndexOptions.CacheMode to Disabled.",
                    nameof(options));
            }

            cacheDirectoryPath = ResolveCacheDirectoryPath(suppliedCacheDirectory, nameof(options));
        }

        var index = new FileIndex(options, resolved, cacheDirectoryPath, hooks);
        try
        {
            await index.SettleAsync(cancellationToken).ConfigureAwait(false);
            lock (index.StateLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                index._view.CompleteOpenLocked();
            }
        }
        catch
        {
            try
            {
                await index.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure) when (cancellationToken.IsCancellationRequested)
            {
                DiagnosticsReport.Send(options.Diagnostics, $"Root {resolved.Root}: cleanup of the cancelled open failed: {failure.Message}");
            }
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }

        return index;
    }

    /// <summary>
    ///     The full cache directory path. A string that cannot be made into a path is an invalid option, unlike a
    ///     path the file system refuses, which the open settles.
    /// </summary>
    static string ResolveCacheDirectoryPath(string suppliedCacheDirectory, string parameterName)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(suppliedCacheDirectory));
        }
        catch (PathTooLongException exception)
        {
            throw new ArgumentException("FileIndexOptions.CacheDirectory is too long to be a path.", parameterName,
                exception);
        }
    }
}
