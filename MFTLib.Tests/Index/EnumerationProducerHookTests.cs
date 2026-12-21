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

    static void RequireParallelWorkers()
    {
        if (Environment.ProcessorCount < 2)
        {
            Assert.Inconclusive("Requires at least two processors to hold a reader during writer teardown.");
        }
    }
}
