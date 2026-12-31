using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
[DoNotParallelize]
[TestCategory("DumpFile")]
public sealed class MftDumpBlockProducerTests : IDisposable
{
    TempDirectory _tempDirectory = null!;
    string TemporaryDirectoryPath => _tempDirectory.Path;
    string _path = null!;

    public TestContext TestContext { get; set; } = null!;

    static ParseThreadAllocator Allocator => MftBlockProducerPipeline.SharedAllocator;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = new TempDirectory("mftlib-dump");
        _path = Path.Combine(TemporaryDirectoryPath, "input.mft");
        File.WriteAllBytes(_path, MftDumpFixture.Standard());
    }

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        _tempDirectory.Dispose();
    }

    MftBlockProduceRequest Request() => new()
    {
        Volume = 'T',
        VolumeSerial = 0,
        BlockPath = Path.Combine(TemporaryDirectoryPath, "block.mlix"),
        Store = MemoryBlockDirectory.Anonymous,
        DeleteOnClose = true
    };

    [TestMethod]
    public async Task Produce_IndexesEveryDistinctNonDosNameAndCountsEachFileOnce()
    {
        var records = HardLinkVolume.Records();
        records[0] = records[0] with { OmitFileName = true };
        records.Remove(16);
        await File.WriteAllBytesAsync(_path, HardLinkVolume.Build(records), TestContext.CancellationToken);
        var names = HardLinkVolume.Names(records);
        var files = names.Select(name => name.RecordNumber).Distinct()
            .Count(number => !records[(int)number].IsDirectory);

        var result = await new MftDumpBlockProducer(_path, new FakeTimeProvider()).ProduceAsync(Request(),
            TestContext.CancellationToken);
        using var block = result.Block;
        Assert.AreEqual(((uint)names.Length, (uint)files), BlockHeader.ReadLiveCounts(in block.Header));
        var writer = new BlockWriter(block);
        foreach (var name in names)
        {
            Assert.IsTrue(writer.TryFindFileRow((uint)name.RecordNumber, (uint)name.Parent, name.Name, out var row),
                name.ToString());
            Assert.AreEqual(name.SequenceNumber, block.FileSequenceAt(row));
            Assert.AreEqual(block.RowAt((uint)name.RecordNumber).Size, block.RowAt(row).Size);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Produce_NativeParseUsesSharedBudget(bool liveScanRunning)
    {
        if (liveScanRunning && Environment.ProcessorCount == 1)
        {
            Assert.Inconclusive("A concurrent admitted scan requires at least two processors.");
        }

        using var live = liveScanRunning
            ? await Allocator.AdmitAsync(TestContext.CancellationToken)
            : null;
        var result = await new MftDumpBlockProducer(_path, new FakeTimeProvider()).ProduceAsync(Request(),
            TestContext.CancellationToken);
        using var block = result.Block;
        var counts = ParseControlBlock.ChunkThreadCounts();
        var expected = liveScanRunning ? Environment.ProcessorCount / 2 : Environment.ProcessorCount;

        Assert.IsNotEmpty(counts, "The real native dump parser must have processed a chunk.");
        Assert.IsTrue(counts.All(count => count == expected),
            $"Expected every dump chunk to use {expected} threads; observed {string.Join(", ", counts)}.");
        Assert.AreEqual(liveScanRunning ? 1 : 0, Allocator.RunningScanCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Produce_CancelledScanReleasesRegistrationAndAdmitsWaiter(bool cancelled)
    {
        var testToken = TestContext.CancellationToken;
        var registrations = new List<ParseThreadRegistration>();
        using var cancellation = new CancellationTokenSource();
        Action cancelScan = cancellation.Cancel;
        Task<ParseThreadRegistration>? waiting = null;
        var queuedDuringScan = -1;
        var indexingHandled = 0;
        try
        {
            for (var position = 1; position < Environment.ProcessorCount; position++)
            {
                registrations.Add(await Allocator.AdmitAsync(testToken));
            }

            var progress = new SynchronousProgress<IndexScanProgress>(sample =>
            {
                if (sample.Phase != IndexScanPhase.Indexing ||
                    Interlocked.Exchange(ref indexingHandled, 1) != 0)
                {
                    return;
                }

                waiting = Allocator.AdmitAsync(testToken).AsTask();
                queuedDuringScan = Allocator.QueuedScanCount;
                if (!cancelled)
                {
                    throw new IOException("dump source failed");
                }

                cancelScan();
            });
            var producer = new MftDumpBlockProducer(_path, new FakeTimeProvider());
            var request = Request() with { Progress = progress };
            if (cancelled)
            {
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
                    producer.ProduceAsync(request, cancellation.Token));
            }
            else
            {
                var failure = await Assert.ThrowsExactlyAsync<IOException>(() =>
                    producer.ProduceAsync(request, cancellation.Token));
                Assert.AreEqual("dump source failed", failure.Message);
            }

            using var admitted = await waiting!.WaitAsync(testToken);
            Assert.AreEqual(1, queuedDuringScan, "The dump occupies the last running slot until cancellation.");
            Assert.AreEqual(Environment.ProcessorCount, Allocator.RunningScanCount);
            Assert.AreEqual(0, Allocator.QueuedScanCount);
            Assert.IsFalse(request.Store.Exists(request.BlockPath));
        }
        finally
        {
            foreach (var registration in registrations)
            {
                registration.Dispose();
            }
        }

        Assert.AreEqual(0, Allocator.RunningScanCount);
    }
}
