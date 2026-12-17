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
        var options = FileSystemDirectorySource.CreateDirectoryEnumerationOptions();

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
            DirectorySource = Source,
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
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });
        var directories = new List<string?>();
        var progress = new SynchronousProgress<IndexScanProgress>(report => directories.Add(report.CurrentDirectory));

        using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);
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
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            DirectorySource = Source,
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
            DirectorySource = Source,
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
        var options = new EnumerationProducerOptions { DirectorySource = Source, RootDirectory = _treeRoot, Root = new VolumeKey('T') };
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
        var options = new EnumerationProducerOptions { DirectorySource = Source, RootDirectory = _treeRoot, Root = new VolumeKey('T') };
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
    public void EstimateFromCounts_ProductBeyondThirtyTwoBits_ClampsToTheLayoutMaximum()
    {
        Assert.AreEqual(1717986917u, EnumerationProducer.EstimateFromCounts(100000, 100000));
    }

    [TestMethod]
    public void EstimateFromCounts_SmallTree_IsTheMinimum()
    {
        Assert.AreEqual(4096u, EnumerationProducer.EstimateFromCounts(3, 2));
    }

    [TestMethod]
    public async Task Produce_UnknownLastWriteTimeEntries_MarksUnknownAndIndexesSiblingsAndQueryFiltersExcludeThem()
    {
        var healthyTime = new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var childTime = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        var badFile = TreePath("unknown-time.txt");
        var badDir = TreePath("unknown-dir");
        var childInBadDir = TreePath("unknown-dir", "inside.txt");
        var healthySibling = TreePath("healthy.txt");

        MemoryTree.AddFileWithUnknownLastWriteTime(badFile, length: 12);
        MemoryTree.AddDirectoryWithUnknownLastWriteTime(badDir);
        MemoryTree.AddFile(childInBadDir, length: 7, lastWriteTimeUtc: childTime);
        MemoryTree.AddFile(healthySibling, length: 9, lastWriteTimeUtc: healthyTime);

        foreach (var maximumWorkers in new[] { 1, 2 })
        {
            var snapshot = Produce(out var block, maximumWorkers: maximumWorkers);
            try
            {
                Assert.AreEqual(0u, block.Header.AccessDeniedSubtreeCount);
                Assert.IsFalse(block.Header.IsCapacityExhausted);
                // 7 baseline rows + badFile + badDir + childInBadDir + healthySibling = 11.
                Assert.AreEqual(11u, block.Header.RowCount);
                Assert.AreEqual(11u, block.Header.LiveRowCount);

                var badFileEntry = EnumerationLookupTestAccess.FindByPath(snapshot, badFile);
                Assert.IsTrue(badFileEntry.HasValue);
                var badFileVal = badFileEntry.GetValueOrDefault();
                Assert.IsFalse(badFileVal.IsLastWriteTimeKnown);
                Assert.AreEqual(DateTime.MinValue, badFileVal.LastWriteTime);
                Assert.AreEqual(12L, badFileVal.Size);
                ref readonly var badFileRow = ref block.Rows[(int)badFileVal.RowIndex];
                Assert.AreNotEqual(RowFlags.None, badFileRow.Flags & RowFlags.LastWriteTimeUnknown);
                Assert.AreEqual(0L, badFileRow.ModifiedTicks);

                var badDirEntry = EnumerationLookupTestAccess.FindByPath(snapshot, badDir);
                Assert.IsTrue(badDirEntry.HasValue);
                var badDirVal = badDirEntry.GetValueOrDefault();
                Assert.IsTrue(badDirVal.IsDirectory);
                Assert.IsFalse(badDirVal.IsLastWriteTimeKnown);
                Assert.AreEqual(DateTime.MinValue, badDirVal.LastWriteTime);
                ref readonly var badDirRow = ref block.Rows[(int)badDirVal.RowIndex];
                Assert.AreNotEqual(RowFlags.None, badDirRow.Flags & RowFlags.LastWriteTimeUnknown);
                Assert.AreEqual(0L, badDirRow.ModifiedTicks);

                var siblingEntry = EnumerationLookupTestAccess.FindByPath(snapshot, healthySibling);
                Assert.IsTrue(siblingEntry.HasValue);
                var siblingVal = siblingEntry.GetValueOrDefault();
                Assert.IsTrue(siblingVal.IsLastWriteTimeKnown);
                Assert.AreEqual(healthyTime, siblingVal.LastWriteTime);

                var childEntry = EnumerationLookupTestAccess.FindByPath(snapshot, childInBadDir);
                Assert.IsTrue(childEntry.HasValue);
                var childVal = childEntry.GetValueOrDefault();
                Assert.IsTrue(childVal.IsLastWriteTimeKnown);
                Assert.AreEqual(childTime, childVal.LastWriteTime);
            }
            finally
            {
                await snapshot.ReleaseNowAsync();
            }
        }

        await using var index = await FileIndex.OpenAsync(
            Fixture.Options(producer: ProducerSelection.WalkOnly), TestContext.CancellationToken);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(11u, index.Status.Block!.LiveRowCount);

        var allNames = index.Search(new SearchQuery(namePattern: null), TestContext.CancellationToken).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.AreEqual(11, allNames.Count);
        Assert.Contains("unknown-time.txt", allNames);
        Assert.Contains("unknown-dir", allNames);
        Assert.Contains("inside.txt", allNames);
        Assert.Contains("healthy.txt", allNames);

        var minFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMinimum = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("unknown-time.txt", minFiltered);
        Assert.DoesNotContain("unknown-dir", minFiltered);
        Assert.Contains("inside.txt", minFiltered);
        Assert.Contains("healthy.txt", minFiltered);

        var maxFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMaximum = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("unknown-time.txt", maxFiltered);
        Assert.DoesNotContain("unknown-dir", maxFiltered);
        Assert.Contains("inside.txt", maxFiltered);
        Assert.Contains("healthy.txt", maxFiltered);
    }

    [TestMethod]
    public async Task OpenAsync_RootDirectoryWithUnknownLastWriteTime_SettlesReadyAndMarksRowZeroUnknown()
    {
        var healthyTime = new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var badRoot = TreePath("unknown-root");
        var childFile = Path.Combine(badRoot, "child.txt");

        MemoryTree.AddDirectoryWithUnknownLastWriteTime(badRoot, FileAttributes.Hidden);
        MemoryTree.AddFile(childFile, length: 17, lastWriteTimeUtc: healthyTime);

        Assert.IsTrue(MemoryTree.TryReadDirectory(badRoot, out var attributes, out var lastWriteTimeUtc));
        Assert.AreEqual(FileAttributes.Hidden | FileAttributes.Directory, attributes);
        Assert.IsNull(lastWriteTimeUtc);
        Assert.IsTrue(ResolvedRoot.Exists(MemoryTree, badRoot));

        var options = new FileIndexOptions
        {
            Root = RootKey.FromDirectory(badRoot),
            Producer = ProducerSelection.WalkOnly,
            DirectorySource = MemoryTree,
            FinalPath = path => new FinalPathResolution(path, null),
            CacheMode = CacheMode.Disabled,
            BlockStore = MemoryBlockDirectory.Anonymous
        };
        var resolved = RootResolution.Resolve(RootKind.PrepareOpenOptions(options));
        Assert.IsTrue(resolved.IsPresent);

        await using var index = await FileIndex.OpenAsync(options, TestContext.CancellationToken);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(2u, index.Status.Block!.LiveRowCount);

        var block = index.CurrentBlock!.Block;
        ref readonly var rootRow = ref block.Rows[0];
        Assert.AreNotEqual(RowFlags.None, rootRow.Flags & RowFlags.LastWriteTimeUnknown);
        Assert.IsFalse(rootRow.LastWriteTimeKnown);
        Assert.AreEqual(0L, rootRow.ModifiedTicks);
        Assert.AreEqual(DateTime.MinValue, rootRow.ModifiedUtc);
        Assert.AreEqual((uint)(FileAttributes.Hidden | FileAttributes.Directory), rootRow.Attributes);

        var all = index.Search(new SearchQuery(namePattern: null), TestContext.CancellationToken).ToArray();
        Assert.HasCount(2, all);
        var rootEntry = all.Single(entry => entry.IsDirectory);
        Assert.IsFalse(rootEntry.IsLastWriteTimeKnown);
        Assert.AreEqual(DateTime.MinValue, rootEntry.LastWriteTime);
        var childEntry = all.Single(entry => !entry.IsDirectory);
        Assert.AreEqual("child.txt", childEntry.Name);
        Assert.IsTrue(childEntry.IsLastWriteTimeKnown);
        Assert.AreEqual(healthyTime, childEntry.LastWriteTime);
        Assert.AreEqual(17L, childEntry.Size);

        var minFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMinimum = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).ToArray();
        Assert.HasCount(1, minFiltered);
        Assert.AreEqual("child.txt", minFiltered[0].Name);

        var maxFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMaximum = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).ToArray();
        Assert.HasCount(1, maxFiltered);
        Assert.AreEqual("child.txt", maxFiltered[0].Name);
    }

    [TestMethod]
    public void DirectoryRead_UnexpectedPerEntryBufferFailure_WrapsWithEntryPathAndInnerException()
    {
        const string badName = "bad\0dir";
        var source = new SingleEntryDirectorySource(_treeRoot, badName, isDirectory: true);
        var options = new EnumerationProducerOptions
        {
            DirectorySource = source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T'),
            DirectoryWalk = DirectoryWalkOptions.Admit(new DirectoryWalkOptions
            {
                PrunedDirectoryPaths = [TreePath("Documents")]
            })
        };
        var reader = new EnumerationDirectoryReader(options);

        var thrown = Assert.ThrowsExactly<InvalidOperationException>(
            () => reader.Read(new EnumerationDirectoryWork(_treeRoot, 0), CancellationToken.None));

        var expectedPath = Path.Join(_treeRoot, badName);
        Assert.Contains(expectedPath, thrown.Message);
        Assert.IsInstanceOfType<ArgumentException>(thrown.InnerException);
    }

    [TestMethod]
    public async Task OpenAsync_UnexpectedPerEntryBufferFailure_ReportsProducerFailedWithEntryPath()
    {
        const string badName = "bad\0dir";
        var source = new SingleEntryDirectorySource(_treeRoot, badName, isDirectory: true);
        var options = Fixture.Options(producer: ProducerSelection.WalkOnly) with
        {
            DirectorySource = source,
            DirectoryWalk = new DirectoryWalkOptions
            {
                PrunedDirectoryPaths = [TreePath("Documents")]
            }
        };

        await using var index = await FileIndex.OpenAsync(options, TestContext.CancellationToken);

        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.IsNotNull(index.Status.Failure);
        Assert.AreEqual(RootFailureKind.ProducerFailed, index.Status.Failure.Kind);
        Assert.Contains(Path.Join(_treeRoot, badName), index.Status.Failure.Message);
    }

    [TestMethod]
    public void ShouldWrapEntryFailure_ExcludesCancellationAndSkippedSubtreeExceptions()
    {
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new OperationCanceledException()));
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new UnauthorizedAccessException()));
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new DirectoryNotFoundException()));
        Assert.IsFalse(EnumerationDirectoryReader.ShouldWrapEntryFailure(new IOException()));

        Assert.IsTrue(EnumerationDirectoryReader.ShouldWrapEntryFailure(new ArgumentException("bad")));
        Assert.IsTrue(EnumerationDirectoryReader.ShouldWrapEntryFailure(new InvalidOperationException("bad")));
        Assert.IsTrue(EnumerationDirectoryReader.ShouldWrapEntryFailure(new FormatException("bad")));
    }

    [TestMethod]
    public void WrapEntryFailure_NamesEntryPathOrFallsBackToDirectoryPathWhenEntryNameIsEmpty()
    {
        var inner = new ArgumentException("bad entry");
        var withName = EnumerationDirectoryReader.WrapEntryFailure(_treeRoot, "child.txt", inner);
        Assert.Contains(Path.Join(_treeRoot, "child.txt"), withName.Message);
        Assert.Contains("bad entry", withName.Message);
        Assert.AreSame(inner, withName.InnerException);

        var withoutName = EnumerationDirectoryReader.WrapEntryFailure(_treeRoot, ReadOnlySpan<char>.Empty, inner);
        Assert.Contains(_treeRoot, withoutName.Message);
        Assert.Contains("bad entry", withoutName.Message);
        Assert.AreSame(inner, withoutName.InnerException);
    }

    sealed class SingleEntryDirectorySource(string rootDirectory, string entryName, bool isDirectory) : IDirectorySource
    {
        public void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer
        {
            consumer.BeforeAdvance();
            if (DirectoryWalkOptions.PathComparer.Equals(path, rootDirectory))
            {
                var attributes = isDirectory ? FileAttributes.Directory : FileAttributes.Normal;
                consumer.Accept(new DirectoryEntry(entryName, isDirectory, attributes, 0,
                    new DateTimeOffset(MemoryDirectoryTree.DefaultLastWriteTimeUtc)));
                consumer.BeforeAdvance();
            }
        }

        public bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime? lastWriteTimeUtc)
        {
            attributes = FileAttributes.Directory;
            lastWriteTimeUtc = MemoryDirectoryTree.DefaultLastWriteTimeUtc;
            return true;
        }
    }
}
