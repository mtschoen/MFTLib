using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

public sealed partial class EnumerationProducerHookTests
{
    BlockFile CreateWalkBlock(uint slotCapacity = 4096, uint namePoolCapacity = 1048576) =>
        TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: slotCapacity, namePoolCapacity: namePoolCapacity, volumeSerial: 1);

    EnumerationProducer CreateProducer(IDirectorySource source, Action<string>? handoffPublished = null) =>
        new(new EnumerationProducerOptions
        {
            DirectorySource = source,
            RootDirectory = _treeRoot,
            Root = new VolumeKey('T')
        })
        {
            HandoffPublished = handoffPublished
        };

    [TestMethod]
    public async Task Produce_WhenTheRootRowDoesNotFitAndNothingCanGrowTheBlock_StopsWithAnEmptyExhaustedBlock()
    {
        using var block = CreateWalkBlock(slotCapacity: 4, namePoolCapacity: 16);
        var writer = new BlockWriter(block);

        await EnumerationWalkTestSupport.ProduceAsync(CreateProducer(Source), writer, null, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.IsTrue(writer.CapacityExhausted);
        Assert.AreEqual(0u, writer.RowCount);
    }

    [TestMethod]
    public async Task Produce_WhenPublicationFails_ReturnsTheWorkerFailureToTheCaller()
    {
        RequireParallelWorkers();
        var failure = new InvalidOperationException("directory publication failed");
        var producer = CreateProducer(Source, _ => throw failure);
        using var block = CreateWalkBlock();
        var writer = new BlockWriter(block);
        using var reservation = await EnumerationWalkTestSupport.ReserveSlotsAsync(2, TestContext.CancellationToken);

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            EnumerationWalkTestSupport.ProduceAsync(producer, writer, null, TestContext.CancellationToken,
                maximumWorkers: 2).WaitAsync(TestContext.CancellationToken));

        Assert.AreSame(failure, thrown);
    }

    [TestMethod]
    [DataRow(typeof(IOException))]
    [DataRow(typeof(UnauthorizedAccessException))]
    [DataRow(typeof(ArgumentException))]
    [DataRow(typeof(NotSupportedException))]
    public async Task Produce_WhenTheRootCannotBeDescribed_WritesItWithAnUnknownLastWriteTimeAndWalksOn(Type faultType)
    {
        var source = new RootDescriptionFaultSource(Source, (Exception)Activator.CreateInstance(faultType)!);
        using var block = CreateWalkBlock();
        var writer = new BlockWriter(block);

        await EnumerationWalkTestSupport.ProduceAsync(CreateProducer(source), writer, null, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.IsFalse(block.Rows[0].LastWriteTimeKnown);
        Assert.AreEqual(7u, writer.RowCount);
    }

    /// <summary>
    ///     A reader that faults only after the writer has run out of room is never taken: the fault surfaces while
    ///     the walk drains, and it is the walk's failure when nothing else failed.
    /// </summary>
    [TestMethod]
    public async Task Produce_ReaderFaultAfterTheWalkStoppedForCapacity_SurfacesFromTheDrain()
    {
        RequireParallelWorkers();
        _treeRoot = Path.Combine(_treeRoot, "faults");
        for (var file = 0; file < 10; file++)
        {
            AddFile(Path.Combine(_treeRoot, "a", $"file-{file}.txt"));
        }

        AddDirectory(Path.Combine(_treeRoot, "b"));
        var sentinel = new InvalidOperationException("reader fault after capacity stop");
        var capacityReached = new TestGate();
        var readerStarted = new TestGate();
        var source = new HeldFaultSource(Source, Path.Combine(_treeRoot, "b"), capacityReached, readerStarted, sentinel,
            TestContext.CancellationToken);
        var progress = new SynchronousProgress<IndexScanProgress>(report =>
        {
            if (report.CurrentDirectory == Path.Combine(_treeRoot, "a"))
            {
                capacityReached.MarkEntered();
                TestGate.WaitSynchronously(readerStarted.Entered, TestContext.CancellationToken);
            }
        });
        using var block = CreateWalkBlock(slotCapacity: 6);
        var writer = new BlockWriter(block);

        try
        {
            using (await EnumerationWalkTestSupport.ReserveSlotsAsync(2, TestContext.CancellationToken))
            {
                var produce = EnumerationWalkTestSupport.ProduceAsync(CreateProducer(source), writer, progress,
                    CancellationToken.None, maximumWorkers: 2);
                await Task.WhenAll(capacityReached.Entered, readerStarted.Entered)
                    .WaitAsync(TestContext.CancellationToken);
                capacityReached.Release();
                var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                    produce.WaitAsync(TestContext.CancellationToken));

                Assert.AreSame(sentinel, thrown);
                Assert.IsTrue(writer.CapacityExhausted);
            }
        }
        finally
        {
            capacityReached.Release();
        }
    }

    /// <summary>
    ///     Two readers fault while the writer waits on the first completion. The first fault is the walk's failure;
    ///     the second, already published, is discarded with the drained hand-off.
    /// </summary>
    [TestMethod]
    public async Task Produce_TwoReaderFaults_FailWithTheFirstAndDrainTheSecond()
    {
        RequireParallelWorkers();
        _treeRoot = Path.Combine(_treeRoot, "faults");
        var failing = new[] { Path.Combine(_treeRoot, "a"), Path.Combine(_treeRoot, "b") };
        var sentinels = failing.Select(path => new InvalidOperationException($"fault in {path}")).ToArray();
        for (var index = 0; index < failing.Length; index++)
        {
            AddDirectory(failing[index]);
            MemoryTree.FailRead(failing[index], sentinels[index]);
        }

        var secondPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0;
        var producer = CreateProducer(Source, path =>
        {
            if (path == _treeRoot)
            {
                return;
            }

            // The first publisher holds the writer's join until the second fault is in the hand-off too.
            if (Interlocked.Increment(ref published) == 1)
            {
                secondPublished.Task.Wait(TestContext.CancellationToken);
            }
            else
            {
                secondPublished.TrySetResult();
            }
        });
        using var block = CreateWalkBlock();
        var writer = new BlockWriter(block);

        using (await EnumerationWalkTestSupport.ReserveSlotsAsync(2, TestContext.CancellationToken))
        {
            var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                EnumerationWalkTestSupport.ProduceAsync(producer, writer, null, CancellationToken.None,
                    maximumWorkers: 2).WaitAsync(TestContext.CancellationToken));

            Assert.IsTrue(sentinels.Any(sentinel => ReferenceEquals(sentinel, thrown)), thrown.Message);
            Assert.AreEqual(2, published);
        }
    }

    /// <summary>Reads through to <paramref name="inner" /> but fails the description of every directory.</summary>
    sealed class RootDescriptionFaultSource(IDirectorySource inner, Exception fault) : IDirectorySource
    {
        public void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer =>
            inner.Read(path, consumer);

        public bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime? lastWriteTimeUtc) =>
            throw fault;
    }

    /// <summary>Holds the read of one directory until <paramref name="release" /> opens, then fails it.</summary>
    sealed class HeldFaultSource(IDirectorySource inner, string heldPath, TestGate release, TestGate started,
        Exception fault, CancellationToken testToken) : IDirectorySource
    {
        public void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer
        {
            if (!DirectoryWalkOptions.PathComparer.Equals(path, heldPath))
            {
                inner.Read(path, consumer);
                return;
            }

            started.MarkEntered();
            release.WaitForRelease(testToken);
            throw fault;
        }

        public bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime? lastWriteTimeUtc) =>
            inner.TryReadDirectory(path, out attributes, out lastWriteTimeUtc);
    }
}
