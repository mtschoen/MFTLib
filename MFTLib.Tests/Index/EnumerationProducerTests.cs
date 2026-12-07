using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

// The partial fixture keeps the producer's content and concurrency contracts together with shared block ownership.
[TestClass]
public sealed partial class EnumerationProducerTests : EnumerationProducerTestBase
{
    [TestMethod]
    public async Task Produce_WritesARootPlusEveryDirectoryAndFile()
    {
        var snapshot = Produce(out var block);
        try
        {
            // Root, Documents, Projects, Pictures, readme.md, report.pdf, holiday.jpg.
            Assert.AreEqual(7u, block.Header.RowCount);
            Assert.AreEqual(0u, block.Header.AccessDeniedSubtreeCount);
            Assert.IsFalse(block.Header.IsCapacityExhausted);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task EnumerationWalk_WritesEveryFileWhateverItsName()
    {
        var snapshot = Produce(out var block);
        try
        {
            Assert.AreEqual(7u, block.Header.RowCount);
            Assert.IsTrue(EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents", "readme.md")).HasValue);
            Assert.IsTrue(EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents", "Projects", "report.pdf")).HasValue);
            Assert.IsTrue(EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Pictures", "holiday.jpg")).HasValue);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void CreateDirectoryEnumerationOptions_CarriesTheMeasuredFetchBufferSize()
    {
        var options = EnumerationProducer.CreateDirectoryEnumerationOptions();

        Assert.AreEqual(0, options.BufferSize);
    }

    [TestMethod]
    public async Task Produce_BuildsPathsThatMatchTheRealTree()
    {
        var snapshot = Produce(out _);
        try
        {
            var entry = EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents", "Projects", "report.pdf"));
            Assert.IsTrue(entry.HasValue);
            var entryVal = entry.GetValueOrDefault();
            Assert.AreEqual(100L, entryVal.Size);
            Assert.IsFalse(entryVal.IsDirectory);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_MarksDirectoriesAsDirectoriesWithZeroSize()
    {
        var snapshot = Produce(out _);
        try
        {
            var documents = EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents"));
            Assert.IsTrue(documents.HasValue);
            var docVal = documents.GetValueOrDefault();
            Assert.IsTrue(docVal.IsDirectory);
            Assert.AreEqual(0L, docVal.Size);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_RootRowIsRowZeroAndParentsItself()
    {
        var snapshot = Produce(out var block);
        try
        {
            Assert.AreEqual(0u, block.Header.RootRow);
            Assert.AreEqual(0u, block.Rows[0].ParentRow);
            Assert.IsTrue(block.Rows[0].IsDirectory);
            Assert.AreEqual(_treeRoot.Length, NamePool.ReadRowName(block, 0).Length);
            Assert.AreEqual(_treeRoot, NamePool.ReadRowName(block, 0).ToString());

            for (uint row = 1; row < block.Header.RowCount; row++)
            {
                Assert.IsLessThan(row, block.Rows[(int)row].ParentRow);
                Assert.IsTrue(block.Rows[(int)block.Rows[(int)row].ParentRow].IsDirectory);
                Assert.AreEqual((ushort)0, block.SequenceNumbers[(int)row]);
            }
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_RootRowCarriesTheRootDirectoriesRealLastWriteTimeAndAttributes()
    {
        var rootMoment = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(_treeRoot, rootMoment);
        var snapshot = Produce(out var block);
        try
        {
            ref readonly var root = ref block.Rows[0];
            Assert.IsTrue(root.LastWriteTimeKnown);
            Assert.AreEqual(rootMoment, root.ModifiedUtc, "The root row must not be stamped with the scan clock.");
            Assert.AreEqual((uint)(new DirectoryInfo(_treeRoot).Attributes | FileAttributes.Directory), root.Attributes);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_UnreadableRoot_MarksTheRootLastWriteTimeUnknownInsteadOfStampingTheClock()
    {
        var existingRoot = _treeRoot;
        _treeRoot = Path.Combine(existingRoot, "missing");
        var snapshot = Produce(out var block);
        try
        {
            ref readonly var root = ref block.Rows[0];
            Assert.IsFalse(root.LastWriteTimeKnown);
            Assert.AreEqual(0L, root.ModifiedTicks);
            Assert.IsTrue(root.IsDirectory);
        }
        finally
        {
            _treeRoot = existingRoot;
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_ProducerKindOnTheBlockIsEnumerationSoIdsCarryThatKind()
    {
        var snapshot = Produce(out _);
        try
        {
            var entry = EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Pictures", "holiday.jpg"));
            Assert.AreEqual(ProducerKind.Enumeration, entry!.Value.RecordKey.ProducerKind);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_ReportsProgress()
    {
        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));

        var observed = new List<IndexScanProgress>();
        var reportingThreadIds = new HashSet<int>();
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });

        using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);
        var callingThreadId = Environment.CurrentManagedThreadId;
        producer.Produce(created.Writer, new SynchronousProgress<IndexScanProgress>(report =>
        {
            reportingThreadIds.Add(Environment.CurrentManagedThreadId);
            observed.Add(report);
        }), lease, CancellationToken.None);

        Assert.AreEqual(7u, created.Writer.RowCount);
        Assert.IsNotEmpty(observed, "the walk visited at least one directory");
        Assert.HasCount(1, reportingThreadIds, "all progress reports came from one thread");
        Assert.AreEqual(callingThreadId, reportingThreadIds.Single(), "all progress reports came from the calling thread");
        Assert.AreEqual(IndexScanPhase.Enumerating, observed[0].Phase);
        Assert.AreEqual(new VolumeKey('T'), observed[0].Root);
        Assert.AreAllDistinct(observed.Select(report => report.CurrentDirectory!).ToArray());
        for (var i = 1; i < observed.Count; i++)
        {
            Assert.IsGreaterThanOrEqualTo(observed[i - 1].WrittenRowCount, observed[i].WrittenRowCount, "counts are nondecreasing");
        }
        Assert.AreEqual(7u, observed[^1].WrittenRowCount);
    }

    [TestMethod]
    public async Task Produce_ExhaustedSlotCapacity_SetsCapacityExhaustedAndDoesNotThrow()
    {
        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 3, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });
        var progress = new RecordingProgress();

        using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);
        producer.Produce(created.Writer, progress, lease, CancellationToken.None, maximumWorkers: 1);

        Assert.IsTrue(created.Writer.CapacityExhausted);

        // Root (Documents, Pictures both fit in the 3-row capacity) is always walked, then
        // exactly one of Documents or Pictures fails to write its first entry and trips
        // capacity exhausted. The walk must stop there instead of also opening the other sibling
        // directory, so at most two directories are ever visited.
        Assert.HasCount(2, progress.Directories);
    }

    [TestMethod]
    public async Task Produce_DirectorySymbolicLink_RecordsRowButDoesNotFollowIt()
    {
        var linkPath = Path.Combine(_treeRoot, "RootLink");
        Exception? linkFailure = null;
        try
        {
            Directory.CreateSymbolicLink(linkPath, _treeRoot);
        }
        catch (Exception exception)
        {
            linkFailure = exception;
        }
        if (linkFailure is not null)
        {
            Assert.Inconclusive($"Could not create a directory symbolic link: {linkFailure.Message}");
        }

        var snapshot = Produce(out var block);
        try
        {
            // Root, Documents, Projects, Pictures, readme.md, report.pdf, holiday.jpg, RootLink.
            Assert.AreEqual(8u, block.Header.RowCount);
            Assert.IsFalse(block.Header.IsCapacityExhausted);

            var link = EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "RootLink"));
            Assert.IsTrue(link.HasValue);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_IndexesHiddenAndSystemEntries()
    {
        // Hidden on Windows is an attribute bit; on Linux and macOS it is a leading-dot naming
        // convention. Giving the file both makes the assertion meaningful on every platform.
        const string hiddenName = ".hidden.txt";
        var hiddenPath = Path.Combine(_treeRoot, hiddenName);
        await File.WriteAllTextAsync(hiddenPath, "secret", TestContext.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hiddenPath, File.GetAttributes(hiddenPath) | FileAttributes.Hidden);
        }

        var snapshot = Produce(out _);
        try
        {
            var entry = EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, hiddenName));
            Assert.IsTrue(entry.HasValue);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_MissingRootDirectory_CountsAnAccessDeniedSubtreeAndDoesNotThrow()
    {
        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            RootDirectory = Path.Combine(_treeRoot, "does-not-exist"),
            Root = new VolumeKey('T')
        });

        using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);
        Action<BlockWriter, IProgress<IndexScanProgress>?, EnumerationWalkLimit.Lease,
            CancellationToken, int> produce = producer.Produce;
        produce(created.Writer, null, lease, CancellationToken.None, int.MaxValue);

        Assert.AreEqual(1u, created.Writer.RowCount);
        Assert.AreEqual(1u, block.Header.AccessDeniedSubtreeCount);
        Assert.IsFalse(created.Writer.CapacityExhausted);
    }

    [TestMethod]
    public async Task Produce_HonoursCancellation()
    {
        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var token = cancellation.Token;

        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });

        using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);
        Assert.ThrowsExactly<OperationCanceledException>(
            () => producer.Produce(created.Writer, progress: null, lease, token));
    }

    [TestMethod]
    [DataRow("io")]
    [DataRow("unauthorized")]
    [DataRow("notfound")]
    public void DirectoryRead_FaultAfterOneEntryKeepsItsOwnedPrefix(string exceptionKind)
    {
        Exception CreateException() => exceptionKind switch
        {
            "io" => new IOException("scripted directory read failure"),
            "unauthorized" => new UnauthorizedAccessException("scripted directory access denial"),
            "notfound" => new DirectoryNotFoundException("scripted directory disappearance"),
            _ => throw new ArgumentOutOfRangeException(nameof(exceptionKind))
        };

        var observations = new List<int>();
        var options = new EnumerationProducerOptions { RootDirectory = _treeRoot, Root = new VolumeKey('T') };
        var reader = new EnumerationDirectoryReader(options)
        {
            BeforeMoveNext = (_, observed) =>
            {
                observations.Add(observed);
                if (observed == 1)
                {
                    throw CreateException();
                }
            }
        };
        var result = reader.Read(new EnumerationDirectoryWork(_treeRoot, 0), CancellationToken.None);
        Assert.IsTrue(result.SubtreeSkipped);
        Assert.HasCount(1, result.Entries);
        Assert.IsGreaterThan(0, result.Name(result.Entries[0]).Length);
        Assert.AreEqual(0u, result.Entries[0].Columns.ParentRow);
        Assert.AreEqual((ushort)0, result.Entries[0].Columns.SequenceNumber);
        Assert.AreSequenceEqual([0, 1], observations);
    }

    [TestMethod]
    public void DirectoryRead_UnexpectedExceptionEscapesUnchanged()
    {
        var observations = new List<int>();
        var failure = new InvalidOperationException("unexpected reader fault");
        var options = new EnumerationProducerOptions { RootDirectory = _treeRoot, Root = new VolumeKey('T') };
        var reader = new EnumerationDirectoryReader(options)
        {
            BeforeMoveNext = (_, observed) =>
            {
                observations.Add(observed);
                if (observed == 1)
                {
                    throw failure;
                }
            }
        };
        var thrown = Assert.ThrowsExactly<InvalidOperationException>(
            () => reader.Read(new EnumerationDirectoryWork(_treeRoot, 0), CancellationToken.None));
        Assert.AreSame(failure, thrown);
        Assert.AreSequenceEqual([0, 1], observations);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void DirectoryRead_CancellationAfterOneEntryThrowsOperationCanceledException(int entryCount)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Action cancel = cancellation.Cancel;
        var directory = Directory.CreateDirectory(Path.Combine(_treeRoot, "cancellation"));
        for (var entry = 0; entry < entryCount; entry++)
        {
            File.WriteAllText(Path.Combine(directory.FullName, $"entry-{entry}"), "content");
        }
        var options = new EnumerationProducerOptions { RootDirectory = directory.FullName, Root = new VolumeKey('T') };
        var reader = new EnumerationDirectoryReader(options)
        {
            BeforeMoveNext = (_, observed) =>
            {
                if (observed == Math.Min(entryCount, 1))
                {
                    cancel();
                }
            }
        };
        var thrown = Assert.ThrowsExactly<OperationCanceledException>(
            () => reader.Read(new EnumerationDirectoryWork(directory.FullName, 0), token));
        Assert.AreEqual(token, thrown.CancellationToken);
    }

    [TestMethod]
    public async Task Produce_ParallelAndSequentialHaveEquivalentGeneratedTreeContent()
    {
        EnumerationWalkTestSupport.GenerateBranchingTree(_treeRoot, 4, 3, 3);
        const int fixedYear = 2026;
        const int fixedHour = 12;
        var fixedTime = new DateTime(fixedYear, 1, 1, fixedHour, 0, 0, DateTimeKind.Utc);
        foreach (var dir in Directory.EnumerateDirectories(_treeRoot, "*", SearchOption.AllDirectories))
        {
            Directory.SetLastWriteTimeUtc(dir, fixedTime);
        }
        foreach (var file in Directory.EnumerateFiles(_treeRoot, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, fixedTime);
        }
        var expected = EnumerationWalkTestSupport.FileSystemInventory(_treeRoot).ToHashSet();
        var sequential = Produce(out var firstBlock, maximumWorkers: 1);
        try
        {
            var parallel = Produce(out var secondBlock, maximumWorkers: 2);
            try
            {
                Assert.IsFalse(firstBlock.Header.IsCapacityExhausted);
                Assert.IsFalse(secondBlock.Header.IsCapacityExhausted);
                Assert.AreEqual(firstBlock.Header.AccessDeniedSubtreeCount, secondBlock.Header.AccessDeniedSubtreeCount);
                Assert.IsTrue(EnumerationWalkTestSupport.Inventory(sequential[0])
                    .SetEquals(EnumerationWalkTestSupport.Inventory(parallel[0])));
                Assert.IsTrue(expected.SetEquals(EnumerationWalkTestSupport.Inventory(sequential[0])));
                Assert.IsTrue(expected.SetEquals(EnumerationWalkTestSupport.Inventory(parallel[0])));
            }
            finally
            {
                await parallel.ReleaseNowAsync();
            }
        }
        finally
        {
            await sequential.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void EstimateRowCount_IsAtLeastTheMinimumAndDoesNotThrowOnAMissingDirectory()
    {
        Assert.IsGreaterThan(0u, EnumerationProducer.EstimateRowCount(_treeRoot, FileSystemDirectorySource.Instance));
        Assert.IsGreaterThan(0u, EnumerationProducer.EstimateRowCount(Path.Combine(_treeRoot, "nope"), FileSystemDirectorySource.Instance));
    }

    [TestMethod]
    public void EstimateFromCounts_ProductBeyondThirtyTwoBits_ClampsToTheLayoutMaximum()
    {
        Assert.AreEqual(1717986917u, EnumerationProducer.EstimateFromCounts(100000, 100000));
    }

    [TestMethod]
    public void EstimateFromCounts_SmallTree_IsTheMinimum()
    {
        Assert.AreEqual(4096u, EnumerationProducer.EstimateFromCounts(3, 2));
    }
}

/// <summary>
///     A synchronous <see cref="IProgress{T}" /> that records every report immediately, unlike
///     <see cref="Progress{T}" />, which posts through a synchronization context and so cannot
///     be asserted on deterministically right after the call that triggered it.
/// </summary>
sealed class RecordingProgress : IProgress<IndexScanProgress>
{
    public List<string?> Directories { get; } = [];

    public void Report(IndexScanProgress value)
    {
        Directories.Add(value.CurrentDirectory);
    }
}

/// <summary>
///     Resolves an entry by full path without touching the lookup engine, which another task in
///     this same wave creates. Path building comes from an earlier wave, so this test file
///     depends only on committed work.
/// </summary>
static class EnumerationLookupTestAccess
{
    public static FileEntry? FindByPath(RootBlock[] snapshot, string fullPath)
    {
        var block = snapshot[0].Block;
        for (var rowIndex = 0u; rowIndex < block.Header.RowCount; rowIndex++)
        {
            var entry = FileEntry.Create(snapshot[0], rowIndex);
            if (string.Equals(entry.Path, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }
}
