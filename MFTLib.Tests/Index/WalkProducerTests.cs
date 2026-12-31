using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

// The partial fixture keeps the producer's content and concurrency contracts together with shared block ownership.
[TestClass]
public sealed partial class WalkProducerTests : WalkProducerTestBase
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
    public async Task Walk_WritesEveryFileWhateverItsName()
    {
        var snapshot = Produce(out var block);
        try
        {
            Assert.AreEqual(7u, block.Header.RowCount);
            Assert.IsTrue(WalkLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents", "readme.md")).HasValue);
            Assert.IsTrue(WalkLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents", "Projects", "report.pdf")).HasValue);
            Assert.IsTrue(WalkLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Pictures", "holiday.jpg")).HasValue);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void CreateDirectoryEnumerationOptions_CarriesTheMeasuredFetchBufferSize()
    {
        var options = FileSystemDirectorySource.CreateDirectoryEnumerationOptions();

        Assert.AreEqual(0, options.BufferSize);
    }

    [TestMethod]
    public async Task Produce_BuildsPathsThatMatchTheRealTree()
    {
        var snapshot = Produce(out _);
        try
        {
            var entry = WalkLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents", "Projects", "report.pdf"));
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
            var documents = WalkLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Documents"));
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
    public async Task Produce_GivesEveryPathOneRowWithOnlyItsInUseAndDirectoryFlags()
    {
        var snapshot = Produce(out var block);
        try
        {
            var names = new List<string>();
            for (uint row = 1; row < block.Header.RowCount; row++)
            {
                var name = NamePool.ReadRowName(block, row).ToString();
                names.Add(name);
                Assert.AreEqual(Path.HasExtension(name) ? RowFlags.InUse : RowFlags.InUse | RowFlags.Directory,
                    block.Rows[(int)row].Flags, name);
                var key = FileEntry.Create(snapshot[0], row).RecordKey;
                Assert.AreEqual(row, key.RecordNumber);
                Assert.AreEqual((ushort)0, key.SequenceNumber);
            }

            Assert.AreSequenceEqual(
                ["Documents", "Pictures", "Projects", "holiday.jpg", "readme.md", "report.pdf"],
                [.. names.Order(StringComparer.Ordinal)]);
            Assert.AreEqual((uint)names.Count + 1, block.Header.LiveRowCount);
            Assert.AreEqual(3u, block.Header.LiveFileCount);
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
    public async Task Produce_ProducerKindOnTheBlockIsWalkSoIdsCarryThatKind()
    {
        var snapshot = Produce(out _);
        try
        {
            var entry = WalkLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "Pictures", "holiday.jpg"));
            Assert.AreEqual(ProducerKind.Walk, entry!.Value.RecordKey.ProducerKind);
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
        var producer = new WalkProducer(new WalkProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });

        using var lease = await WalkLimit.EnterAsync(CancellationToken.None);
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
        Assert.AreEqual(IndexScanPhase.Walking, observed[0].Phase);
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
        var producer = new WalkProducer(new WalkProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });
        var directories = new List<string?>();
        var progress = new SynchronousProgress<IndexScanProgress>(report => directories.Add(report.CurrentDirectory));

        using var lease = await WalkLimit.EnterAsync(CancellationToken.None);
        producer.Produce(created.Writer, progress, lease, CancellationToken.None, maximumWorkers: 1);

        Assert.IsTrue(created.Writer.CapacityExhausted);

        // Root (Documents, Pictures both fit in the 3-row capacity) is always walked, then
        // exactly one of Documents or Pictures fails to write its first entry and trips
        // capacity exhausted. The walk must stop there instead of also opening the other sibling
        // directory, so at most two directories are ever visited.
        Assert.HasCount(2, directories);
    }

    [TestMethod]
    public async Task Produce_MissingRootDirectory_CountsAnAccessDeniedSubtreeAndDoesNotThrow()
    {
        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        var producer = new WalkProducer(new WalkProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = Path.Combine(_treeRoot, "does-not-exist"),
            Root = new VolumeKey('T')
        });

        using var lease = await WalkLimit.EnterAsync(CancellationToken.None);
        Action<BlockWriter, IProgress<IndexScanProgress>?, WalkLimit.Lease,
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

        var producer = new WalkProducer(new WalkProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });

        using var lease = await WalkLimit.EnterAsync(CancellationToken.None);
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
        var options = new WalkProducerOptions { DirectorySource = Source, RootDirectory = _treeRoot, Root = new VolumeKey('T') };
        var reader = new WalkDirectoryReader(options)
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
        var result = reader.Read(new WalkDirectoryWork(_treeRoot, 0), CancellationToken.None);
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
        var options = new WalkProducerOptions { DirectorySource = Source, RootDirectory = _treeRoot, Root = new VolumeKey('T') };
        var reader = new WalkDirectoryReader(options)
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
            () => reader.Read(new WalkDirectoryWork(_treeRoot, 0), CancellationToken.None));
        Assert.AreSame(failure, thrown);
        Assert.AreSequenceEqual([0, 1], observations);
    }

    [TestMethod]
    public void EstimateFromCounts_ProductBeyondThirtyTwoBits_ClampsToTheLayoutMaximum()
    {
        Assert.AreEqual(1717986917u, WalkProducer.EstimateFromCounts(100000, 100000));
    }

    [TestMethod]
    public void EstimateFromCounts_SmallTree_IsTheMinimum()
    {
        Assert.AreEqual(4096u, WalkProducer.EstimateFromCounts(3, 2));
    }

}
