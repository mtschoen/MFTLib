using System.IO.Enumeration;
using System.Runtime.ExceptionServices;

namespace MFTLib.Index;

/// <summary>
///     The managed, substrate-neutral producer. Concurrent directory readers copy names and
///     metadata from <see cref="FileSystemEnumerable{TResult}" /> into owned buffers.
///     One writer commits completed directories before scheduling their children. File names
///     stay in character buffers; only the directory frontier needs full path strings.
/// </summary>
sealed class EnumerationProducer
{
    /// <summary>A root is never sized below this, so a tiny sample cannot starve the block.</summary>
    const uint MinimumEstimatedRowCount = 4096;

    /// <summary>
    ///     Bytes the OS fills per directory fetch; zero keeps the framework default. On a local NTFS
    ///     tree of mostly small directories a 64 KB buffer cost about 10% wall time and 15% CPU
    ///     against the default, because every directory open pays for the larger fetch.
    ///     Docs: https://learn.microsoft.com/en-us/dotnet/api/system.io.enumerationoptions.buffersize
    /// </summary>
    const int EnumerationBufferSizeBytes = 0;

    /// <summary>Creates a producer that walks the tree named by the options.</summary>
    /// <param name="options">The root directory to walk and the drive letter to report progress under.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options" /> is null.</exception>
    public EnumerationProducer(EnumerationProducerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
    }

    /// <summary>The root directory and progress drive letter fixed at construction; they never change during a walk.</summary>
    EnumerationProducerOptions Options { get; }

    /// <summary>
    ///     Replaces an exhausted writer with one over a larger block that already holds every row written so
    ///     far, so the walk continues where it stopped instead of starting again. Null, or a null result,
    ///     stops the walk with the block marked capacity exhausted.
    /// </summary>
    internal Func<BlockWriter, BlockWriter?>? GrowWriter { get; init; }

    internal Action? HandoffWaiting { get; init; }
    internal Action<string>? HandoffPublished { get; init; }
    internal Action<string, int>? BeforeMoveNext { get; init; }

    /// <summary>
    ///     Samples only the root's entries and counts one more root-sized level per root
    ///     directory rather than paying for a full pre-count walk. An underestimate costs a block
    ///     copy, not a second walk: FileIndex grows an exhausted block geometrically while the walk
    ///     continues, up to the block layout's capacity clamp.
    /// </summary>
    public static uint EstimateRowCount(string rootDirectory, IDirectorySource source)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootDirectory);
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            var tally = new TopLevelTally();
            source.Read(rootDirectory, new TopLevelCounts(tally));
            return EstimateFromCounts(tally.TopLevel, tally.Directories);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return MinimumEstimatedRowCount;
        }
    }

    /// <summary>Counts the root's entries and, among them, its directories; the tally lives in a shared box because a source takes its consumer by value.</summary>
    readonly struct TopLevelCounts(TopLevelTally tally) : IDirectoryEntryConsumer
    {
        public void BeforeAdvance()
        {
        }

        public void Accept(in DirectoryEntry entry)
        {
            tally.TopLevel++;
            if (entry.IsDirectory)
            {
                tally.Directories++;
            }
        }
    }

    sealed class TopLevelTally
    {
        public uint TopLevel;
        public uint Directories;
    }

    internal static uint EstimateFromCounts(uint topLevel, uint directories)
    {
        var estimate = topLevel * (directories + 1UL);
        return (uint)Math.Clamp(estimate, MinimumEstimatedRowCount, BlockLayout.MaximumEstimatedRowCount);
    }

    /// <summary>
    ///     Walks the tree concurrently, writing the root as row 0 and every entry after it into
    ///     the writer. A directory the walk options prune is written but not entered; the root is
    ///     never pruned. Row count, capacity exhaustion and the access-denied subtree count are
    ///     stored in the resulting block's header. The walk does not call
    ///     <see cref="BlockWriter.Complete" />; the caller does. A row that does not fit asks
    ///     <see cref="GrowWriter" /> for a larger block and continues in it; the walk stops early only
    ///     when no larger block is available.
    /// </summary>
    /// <param name="writer">The block to write rows into.</param>
    /// <param name="progress">Receives one sample after each directory is enumerated, on the calling thread; may be null.</param>
    /// <param name="baseLease">The base lease for this walk from <see cref="EnumerationWalkLimit" />.</param>
    /// <param name="cancellationToken">Observed before the root row, each directory entry read and each row write.</param>
    /// <param name="maximumWorkers">Maximum concurrent directory readers for the walk, including the one on the base permit.</param>
    /// <exception cref="ArgumentNullException"><paramref name="writer" /> or <paramref name="baseLease" /> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumWorkers" /> is less than 1.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; the block is left partially written.</exception>
    public void Produce(BlockWriter writer, IProgress<IndexScanProgress>? progress,
        EnumerationWalkLimit.Lease baseLease, CancellationToken cancellationToken, int maximumWorkers = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(baseLease);
        baseLease.ThrowIfReleased();
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWorkers, 1);
        cancellationToken.ThrowIfCancellationRequested();

        var workers = Math.Min(maximumWorkers, Environment.ProcessorCount);
        if (!TryWriteRowGrowing(ref writer, 0, Options.RootDirectory, ReadRootColumns(Options.RootDirectory, Options.DirectorySource)))
        {
            return;
        }

        var state = (NextRow: 1u, SkippedCount: 0);

        var reader = new EnumerationDirectoryReader(Options)
        {
            BeforeMoveNext = BeforeMoveNext
        };
        var pending = new Queue<EnumerationDirectoryWork>();
        pending.Enqueue(new EnumerationDirectoryWork(Options.RootDirectory, 0u));

        using var scheduler = new EnumerationWalkScheduler(reader, Options.Root, workers, cancellationToken)
        {
            HandoffWaiting = HandoffWaiting,
            HandoffPublished = HandoffPublished
        };

        ExceptionDispatchInfo? productionFailure = null;
        try
        {
            RootFrontier(ref writer, progress, scheduler, pending, ref state, cancellationToken);
        }
        catch (Exception exception)
        {
            productionFailure = ExceptionDispatchInfo.Capture(exception);
        }

        var drainFailure = scheduler.StopAndDrain();
        cancellationToken.ThrowIfCancellationRequested();
        productionFailure?.Throw();
        drainFailure?.Throw();

        writer.SetAccessDeniedSubtreeCount((uint)state.SkippedCount);
    }

    void RootFrontier(ref BlockWriter writer, IProgress<IndexScanProgress>? progress,
        EnumerationWalkScheduler scheduler, Queue<EnumerationDirectoryWork> pending,
        ref (uint NextRow, int SkippedCount) state, CancellationToken cancellationToken)
    {
        while (pending.Count != 0 || scheduler.OutstandingCount != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnumerationDirectoryBuffer completed;
            if (scheduler.IsSequential)
            {
                completed = scheduler.ReadInline(pending.Dequeue());
            }
            else
            {
                // Dispatch before every take, so readers keep working while this thread commits.
                while (pending.Count != 0 && scheduler.TryStart(pending.Peek()))
                {
                    pending.Dequeue();
                }

                completed = scheduler.Take();
            }

            CommitDirectory(completed, ref writer, pending, ref state.NextRow, ref state.SkippedCount, cancellationToken);
            progress?.Report(new IndexScanProgress(Options.Root, IndexScanPhase.Enumerating, state.NextRow)
            {
                CurrentDirectory = completed.Directory.Path
            });

            if (writer.CapacityExhausted)
            {
                break;
            }
        }
    }

    void CommitDirectory(EnumerationDirectoryBuffer directory, ref BlockWriter writer,
        Queue<EnumerationDirectoryWork> pending, ref uint nextRow, ref int skippedCount,
        CancellationToken cancellationToken)
    {
        var children = new List<EnumerationDirectoryWork>();
        foreach (var entry in directory.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rowIndex = nextRow;
            if (!TryWriteRowGrowing(ref writer, rowIndex, directory.Name(entry), entry.Columns))
            {
                break;
            }

            nextRow = rowIndex + 1;
            if (entry.CanDescend)
            {
                children.Add(new EnumerationDirectoryWork(
                    Path.Join(directory.Directory.Path, directory.Name(entry).ToString()), rowIndex));
            }
        }

        if (directory.SubtreeSkipped)
        {
            if (writer.MarkSubtreeSkipped(directory.Directory.RowIndex) != WriteRefusal.None)
            {
                writer.MarkCapacityExhausted();
            }

            skippedCount++;
        }
        else if (!writer.CapacityExhausted)
        {
            foreach (var child in children)
            {
                pending.Enqueue(child);
            }
        }
    }

    /// <summary>Writes one row, growing the block through <see cref="GrowWriter" /> for as long as it does not fit.</summary>
    bool TryWriteRowGrowing(ref BlockWriter writer, uint rowIndex, ReadOnlySpan<char> name, in RowColumns columns)
    {
        while (writer.TryWriteRow(rowIndex, name, columns) != WriteRefusal.None)
        {
            writer.MarkCapacityExhausted();
            if (GrowWriter?.Invoke(writer) is not { } grown)
            {
                return false;
            }

            writer = grown;
        }

        return true;
    }

    /// <summary>
    ///     The root row's columns, observed from the root directory itself: its real attributes and last-write
    ///     time. A root that cannot be read still gets a row, with the last-write time marked unknown, because the
    ///     walk that follows reports the unreadable directory as a skipped subtree. The clock is never consulted.
    /// </summary>
    static RowColumns ReadRootColumns(string rootDirectory, IDirectorySource source)
    {
        var flags = RowFlags.InUse | RowFlags.Directory;
        var attributes = FileAttributes.Directory;
        var modifiedTicks = 0L;
        try
        {
            if (source.TryReadDirectory(rootDirectory, out var observedAttributes, out var lastWriteTimeUtc))
            {
                attributes = observedAttributes | FileAttributes.Directory;
                if (lastWriteTimeUtc is { } knownLastWriteTimeUtc)
                {
                    modifiedTicks = knownLastWriteTimeUtc.Ticks;
                }
                else
                {
                    flags |= RowFlags.LastWriteTimeUnknown;
                }
            }
            else
            {
                flags |= RowFlags.LastWriteTimeUnknown;
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException
                                              or ArgumentException or NotSupportedException)
        {
            flags |= RowFlags.LastWriteTimeUnknown;
        }

        return new RowColumns(ParentRow: 0, flags, (uint)attributes, Size: 0, modifiedTicks,
            SequenceNumber: 0); // Enumeration has no NTFS sequence number.
    }

    internal static EnumerationOptions CreateDirectoryEnumerationOptions()
    {
        return new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            // An MFT scan sees every record regardless of the hidden or system
            // attribute, so the managed walk must too: the .NET default of skipping
            // Hidden | System would make an enumeration block disagree with an
            // MFT-derived one over the same volume.
            AttributesToSkip = 0,
            BufferSize = EnumerationBufferSizeBytes
        };
    }
}
