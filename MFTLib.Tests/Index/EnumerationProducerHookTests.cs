using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

// The producer cases that install EnumerationWalkLimit's process-wide hooks or hold its shared permits.
[TestClass]
[DoNotParallelize]
public sealed partial class EnumerationProducerHookTests : EnumerationProducerTestBase
{
    [TestMethod]
    public async Task Produce_OverlappingDirectoriesUseTwoAvailableSlots()
    {
        if (Environment.ProcessorCount < 2)
        {
            Assert.Inconclusive("Requires at least two processors to test overlapping directories.");
        }

        var leases = new List<EnumerationWalkLimit.Lease>();
        try
        {
            for (var i = 2; i < Environment.ProcessorCount; i++)
            {
                leases.Add(await EnumerationWalkLimit.EnterAsync(CancellationToken.None));
            }

            var documentsGate = new TestGate();
            var picturesGate = new TestGate();

            EnumerationWalkLimit.Hooks._directoryEntered = (_, path, _) =>
            {
                if (path.EndsWith("Documents", StringComparison.OrdinalIgnoreCase))
                {
                    documentsGate.MarkEntered();
                    documentsGate.WaitForRelease(TestContext.CancellationToken);
                }
                else if (path.EndsWith("Pictures", StringComparison.OrdinalIgnoreCase))
                {
                    picturesGate.MarkEntered();
                    picturesGate.WaitForRelease(TestContext.CancellationToken);
                }
            };

            using var block = TestBlocks.Create(
                Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
                slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
            var created = (Block: block, Writer: new BlockWriter(block));
            var producer = new EnumerationProducer(new EnumerationProducerOptions
            {
                DirectorySource = Source,
                RootDirectory = _treeRoot,
                Root = new VolumeKey('T')
            });

            var task = EnumerationWalkTestSupport.ProduceAsync(producer, created.Writer, null, CancellationToken.None);
            try
            {
                await Task.WhenAll(documentsGate.Entered, picturesGate.Entered).WaitAsync(TestContext.CancellationToken);
            }
            finally
            {
                documentsGate.Release();
                picturesGate.Release();
                await task.WaitAsync(TestContext.CancellationToken);
            }
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
            foreach (var lease in leases)
            {
                lease.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task Produce_ParallelCompletionDoesNotWaitForAnEarlierExtraJob()
    {
        const int minimumProcessors = 2;
        if (Environment.ProcessorCount < minimumProcessors)
        {
            Assert.Inconclusive("Requires at least two processors.");
        }

        AddDirectory(Path.Combine(_treeRoot, "Sub1"));
        AddDirectory(Path.Combine(_treeRoot, "Sub2"));
        AddDirectory(Path.Combine(_treeRoot, "Sub3"));
        AddFile(Path.Combine(_treeRoot, "Sub1", "file1.txt"), 8);
        AddFile(Path.Combine(_treeRoot, "Sub2", "file2.txt"), 8);
        AddFile(Path.Combine(_treeRoot, "Sub3", "file3.txt"), 8);

        var leases = new List<EnumerationWalkLimit.Lease>();
        try
        {
            for (var i = minimumProcessors; i < Environment.ProcessorCount; i++)
            {
                leases.Add(await EnumerationWalkLimit.EnterAsync(CancellationToken.None));
            }

            var firstExtraGate = new TestGate();
            var secondExtraGate = new TestGate();
            var extraCount = 0;
            var observedSecondWhileFirstHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? secondExtraPath = null;
            var secondExtraFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            EnumerationWalkLimit.Hooks._directoryEntered = (_, path, _) =>
            {
                if (string.Equals(path, _treeRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                var count = Interlocked.Increment(ref extraCount);
                if (count == 1)
                {
                    firstExtraGate.MarkEntered();
                    firstExtraGate.WaitForRelease(TestContext.CancellationToken);
                }
                else if (count == 2)
                {
                    secondExtraPath = path;
                    secondExtraGate.MarkEntered();
                    secondExtraGate.WaitForRelease(TestContext.CancellationToken);
                }
            };

            EnumerationWalkLimit.Hooks._directoryExited = (_, path) =>
            {
                if (secondExtraPath is not null &&
                    string.Equals(path, secondExtraPath, StringComparison.OrdinalIgnoreCase))
                {
                    secondExtraFinished.TrySetResult();
                }
            };

            using var block = TestBlocks.Create(
                Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
                slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
            var created = (Block: block, Writer: new BlockWriter(block));
            var producer = new EnumerationProducer(new EnumerationProducerOptions
            {
                DirectorySource = Source,
                RootDirectory = _treeRoot,
                Root = new VolumeKey('T')
            });

            var progress = new SynchronousProgress<IndexScanProgress>(report =>
            {
                if (secondExtraPath is not null &&
                    string.Equals(report.CurrentDirectory, secondExtraPath, StringComparison.OrdinalIgnoreCase))
                {
                    if (!firstExtraGate.IsReleased)
                    {
                        observedSecondWhileFirstHeld.TrySetResult();
                    }
                }
            });

            var task = EnumerationWalkTestSupport.ProduceAsync(producer, created.Writer, progress,
                CancellationToken.None);

            try
            {
                await firstExtraGate.Entered.WaitAsync(TestContext.CancellationToken);
                await secondExtraGate.Entered.WaitAsync(TestContext.CancellationToken);
                secondExtraGate.Release();
                await secondExtraFinished.Task.WaitAsync(TestContext.CancellationToken);
                await observedSecondWhileFirstHeld.Task.WaitAsync(TestContext.CancellationToken);
            }
            finally
            {
                firstExtraGate.Release();
                secondExtraGate.Release();
                await task.WaitAsync(TestContext.CancellationToken);
            }
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
            foreach (var lease in leases)
            {
                lease.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task Produce_HonoursCancellation_MidWalkDrainsAllWorkers()
    {
        EnumerationWalkTestSupport.GenerateBranchingTree(MemoryTree, _treeRoot, 3, 2, 2);
        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Action cancel = cancellation.Cancel;

        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });

        var observation = new EnumerationReadObservation(TestContext.CancellationToken);
        var exitGate = new TestGate();
        var childEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        EnumerationWalkLimit.Hooks._directoryEntered = (root, path, readerToken) =>
        {
            observation.Enter(root, path, readerToken);
            if (!string.Equals(path, _treeRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (childEntered.TrySetResult())
                {
                    cancel();
                }
            }
        };

        EnumerationWalkLimit.Hooks._directoryExited = (root, path) =>
        {
            try
            {
                if (!string.Equals(path, _treeRoot, StringComparison.OrdinalIgnoreCase))
                {
                    exitGate.MarkEntered();
                    exitGate.WaitForRelease(TestContext.CancellationToken);
                }
            }
            finally
            {
                observation.Exit(root, path);
            }
        };

        Task? produceTask = null;
        {
            try
            {
                produceTask = EnumerationWalkTestSupport.ProduceAsync(producer, created.Writer, null, token);
                await childEntered.Task.WaitAsync(TestContext.CancellationToken);
                await exitGate.Entered.WaitAsync(TestContext.CancellationToken);
                Assert.IsFalse(produceTask.IsCompleted, "Produce must wait for workers to drain before completing");
                exitGate.Release();
                var thrown = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => produceTask);
                Assert.AreEqual(cancellation.Token, thrown.CancellationToken);
                Assert.AreEqual(0, observation.Active);
            }
            finally
            {
                exitGate.Release();
                if (produceTask is not null)
                {
                    try
                    {
                        await produceTask.WaitAsync(TestContext.CancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected cancellation drain
                    }
                }
                EnumerationWalkLimit.Hooks.ResetToDefaults();
            }
        }

        using var verifyReservationCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        using var verifyAll = await EnumerationWalkTestSupport.ReserveSlotsAsync(0, verifyReservationCts.Token);
    }

    [TestMethod]
    public async Task Produce_PartialReadFailure_RetainsPrefixAndSkipsDescendants()
    {
        var failingDir = Path.Combine(_treeRoot, "failing");
        var healthyDir = Path.Combine(_treeRoot, "healthy");
        var childOfFailing = Path.Combine(failingDir, "child");
        AddDirectory(failingDir);
        AddDirectory(healthyDir);
        AddDirectory(childOfFailing);
        AddFile(Path.Combine(childOfFailing, "subfile.txt"), 3);
        AddFile(Path.Combine(failingDir, "file1.txt"));
        AddFile(Path.Combine(healthyDir, "healthy.txt"));

        var observation = new EnumerationReadObservation(TestContext.CancellationToken);
        EnumerationWalkLimit.Hooks._directoryEntered = observation.Enter;
        EnumerationWalkLimit.Hooks._directoryExited = observation.Exit;
        var failedDirectories = new List<string>();

        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        })
        {
            BeforeMoveNext = (path, observed) =>
            {
                if (string.Equals(path, failingDir, StringComparison.OrdinalIgnoreCase) && observed == 2)
                {
                    failedDirectories.Add(path);
                    throw new IOException("partial read failure");
                }
            }
        };

        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        try
        {
            using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);
            producer.Produce(created.Writer, progress: null, lease, CancellationToken.None, maximumWorkers: 2);

            Assert.IsFalse(created.Writer.CapacityExhausted);
            Assert.AreEqual(1u, block.Header.AccessDeniedSubtreeCount);
            Assert.AreSequenceEqual([failingDir], failedDirectories);
            Assert.IsFalse(observation.Visits.ContainsKey(childOfFailing), "Descendant of skipped directory must not be visited");
            Assert.IsTrue(observation.Visits.ContainsKey(healthyDir), "Healthy sibling directory must be visited");

            var snapshot = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: _treeRoot);
            var healthyEntry = EnumerationLookupTestAccess.FindByPath([snapshot], Path.Combine(healthyDir, "healthy.txt"));
            Assert.IsNotNull(healthyEntry);
            Assert.IsNotNull(EnumerationLookupTestAccess.FindByPath([snapshot], childOfFailing));
            Assert.IsNotNull(EnumerationLookupTestAccess.FindByPath([snapshot], Path.Combine(failingDir, "file1.txt")));
        }
        finally
        {
            EnumerationWalkLimit.Hooks.ResetToDefaults();
        }
    }

    [TestMethod]
    public async Task Produce_UnexpectedReaderFault_PropagatesSentinelAndDrainsWorkers()
    {
        RequireParallelWorkers();
        CreateDrainTree(2);
        var sentinel = new InvalidOperationException("sentinel reader fault");
        using var observation = new EnumerationDrainObservation(_treeRoot, TestContext.CancellationToken);
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        })
        {
            BeforeMoveNext = observation.FailActiveRead(sentinel)
        };

        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        Task? produceTask = null;
        {
            try
            {
                produceTask = EnumerationDrainObservation.Start(producer, created.Writer, null);
                await observation.Stopped.WaitAsync(TestContext.CancellationToken);
                Assert.IsFalse(produceTask.IsCompleted, "Caller cannot finish before sibling cleanup");
                observation.WorkerExit.Release();
                var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => produceTask.WaitAsync(TestContext.CancellationToken));
                Assert.AreSame(sentinel, thrown);
                Assert.Contains(observation.FaultedPath, observation.Visited);
                Assert.AreEqual(0, observation.Active);
            }
            finally
            {
                observation.WorkerExit.Release();
                if (produceTask is not null)
                {
                    try
                    {
                        await produceTask.WaitAsync(TestContext.CancellationToken);
                    }
                    catch (InvalidOperationException)
                    {
                        // Expected sentinel fault propagation
                    }
                }
            }
        }

        using var verifyReservationCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        using var verifyAll = await EnumerationWalkTestSupport.ReserveSlotsAsync(0, verifyReservationCts.Token);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Produce_WriterAndProgressFaults_PropagateAndDrain(bool failInWriter)
    {
        RequireParallelWorkers();
        CreateDrainTree(2);
        var sentinel = new IOException("sentinel writer or progress fault");
        using var observation = new EnumerationDrainObservation(_treeRoot, TestContext.CancellationToken);
        var failedDirectories = new List<string>();
        var progress = new SynchronousProgress<IndexScanProgress>(report =>
        {
            if (!failInWriter && report.CurrentDirectory != _treeRoot)
            {
                failedDirectories.Add(report.CurrentDirectory!);
                throw sentinel;
            }
        });

        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });

        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        if (failInWriter)
        {
            created.Writer.Hooks._rowCaptured = () =>
            {
                if (created.Writer.RowCount >= 3)
                {
                    throw sentinel;
                }
            };
        }

        Task? produceTask = null;
        {
            try
            {
                produceTask = EnumerationDrainObservation.Start(producer, created.Writer, progress);
                await observation.Stopped.WaitAsync(TestContext.CancellationToken);
                Assert.IsFalse(produceTask.IsCompleted, "Caller cannot finish before sibling cleanup");
                observation.WorkerExit.Release();
                var thrown = await Assert.ThrowsExactlyAsync<IOException>(() => produceTask.WaitAsync(TestContext.CancellationToken));
                Assert.AreSame(sentinel, thrown);
                Assert.HasCount(failInWriter ? 0 : 1, failedDirectories);
                Assert.AreEqual(0, observation.Active);
                Assert.AreEqual(0u, created.Block.Header.AccessDeniedSubtreeCount);
            }
            finally
            {
                observation.WorkerExit.Release();
                if (produceTask is not null)
                {
                    try
                    {
                        await produceTask.WaitAsync(TestContext.CancellationToken);
                    }
                    catch (IOException)
                    {
                        // Expected sentinel fault propagation
                    }
                }
            }
        }

        using var verifyReservationCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        using var verifyAll = await EnumerationWalkTestSupport.ReserveSlotsAsync(0, verifyReservationCts.Token);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Produce_CapacityExhaustion_DrainsWorkersAndStopsDescent(bool testSlotCapacity)
    {
        RequireParallelWorkers();
        CreateDrainTree(2);
        for (var child = 0; child < 2; child++)
        {
            AddDirectory(Path.Combine(_treeRoot, $"child-{child}", "deep"));
        }
        using var observation = new EnumerationDrainObservation(_treeRoot, TestContext.CancellationToken);
        var directories = new List<string?>();
        var progress = new SynchronousProgress<IndexScanProgress>(report => directories.Add(report.CurrentDirectory));
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        });

        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: testSlotCapacity ? 3u : 4096u,
            namePoolCapacity: testSlotCapacity ? 1048576u
                : (uint)(_treeRoot.Length * (_treeRoot.Any(character => character > 127) ? sizeof(char) : 1) + (2 * "child-0".Length)),
            volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        Task? produceTask = null;
        {
            try
            {
                produceTask = EnumerationDrainObservation.Start(producer, created.Writer, progress);
                await observation.Stopped.WaitAsync(TestContext.CancellationToken);
                Assert.IsFalse(produceTask.IsCompleted, "Exhaustion must drain the held reader");
                observation.WorkerExit.Release();
                await produceTask.WaitAsync(TestContext.CancellationToken);
                Assert.IsTrue(created.Writer.CapacityExhausted);
                Assert.AreEqual(0u, block.Header.AccessDeniedSubtreeCount);
                Assert.AreEqual(0, observation.Active);
                Assert.AreEqual(3u, created.Writer.RowCount);
                Assert.HasCount(2, directories);
                Assert.DoesNotContain(path => Path.GetFileName(path) == "deep", observation.Visited,
                    "Descendants of unwritten rows must never be scheduled");
            }
            finally
            {
                observation.WorkerExit.Release();
                if (produceTask is not null)
                {
                    try
                    {
                        await produceTask.WaitAsync(TestContext.CancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected in failure cleanup
                    }
                }
            }
        }

        using var verifyReservationCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        using var verifyAll = await EnumerationWalkTestSupport.ReserveSlotsAsync(0, verifyReservationCts.Token);
    }

    void CreateDrainTree(int children)
    {
        _treeRoot = Path.Combine(_treeRoot, "drain");
        for (var child = 0; child < children; child++)
        {
            AddFile(Path.Combine(_treeRoot, $"child-{child}", "file.txt"), 7);
        }
    }

    static void RequireParallelWorkers()
    {
        if (Environment.ProcessorCount < 2)
        {
            Assert.Inconclusive("Requires at least two processors to hold a reader during writer teardown.");
        }
    }
}
