using Benchmark;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BenchmarkRunnerTests
{
    [TestMethod]
    [DataRow(2, "2.000", "256500 records/s")]
    [DataRow(0, "0.000", "elapsed time below clock resolution")]
    public async Task Run_IndexCatchUp_ReportsTheAppliedBacklogAndColdScan(
        int milliseconds, string median, string rate)
    {
        await using var output = new StringWriter();
        using var temporaryParent = new TempDirectory("benchmark-catch-up");
        var parentPath = temporaryParent.Path;
        var created = new List<string>();
        var clock = new FakeTimeProvider { AutoAdvanceAmount = TimeSpan.FromMilliseconds(milliseconds) };
        var runner = new BenchmarkRunner(output, clock, FixedMemoryAsync, prefix =>
        {
            var directory = Directory.CreateDirectory(Path.Combine(parentPath, $"{prefix}{Guid.NewGuid():N}"));
            created.Add(directory.FullName);
            return directory;
        });

        Assert.AreEqual(0, await runner.RunAsync(["index-catch-up", "--synthetic", "513", "--iterations", "1"]),
            output.ToString());

        var report = Normalize(output.ToString());
        Assert.Contains("513 journal records, 2 batches, 2 hard-link records", report);
        Assert.Contains($"Catch-up median: {median} ms", report);
        Assert.Contains(rate, report);
        Assert.Contains($"Cold index scan median: {median} ms", report);
        Assert.HasCount(1, created);
        Assert.StartsWith("mftlib-index-catch-up-", Path.GetFileName(created[0]));
        Assert.IsFalse(Directory.Exists(created[0]));
        Assert.IsEmpty(Directory.GetFileSystemEntries(temporaryParent.Path));
    }

    [TestMethod]
    [DataRow]
    [DataRow("--synthetic", "0")]
    [DataRow("--synthetic", "1000001")]
    [DataRow("--synthetic", "nonnumeric")]
    [DataRow("--synthetic", "513", "--iterations", "0")]
    [DataRow("--synthetic", "513", "--iterations", "101")]
    public async Task Run_IndexCatchUp_InvalidArguments_ReportUsage(params string[] arguments)
    {
        Assert.AreEqual(1, await _runner.RunAsync(["index-catch-up", .. arguments]));
        Assert.Contains("Usage: Benchmark.exe index-catch-up --synthetic N", _output.ToString());
    }

    [TestMethod]
    public void RequireCatchUpSuccess_NonSucceededResult_ThrowsWithCauseAsInnerException()
    {
        var cause = new IOException("synthetic watch failed");
        var result = new RootOperationResult(new VolumeKey('T'), RootOperationOutcome.Failed, cause);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => BenchmarkRunner.RequireCatchUpSuccess(result));

        Assert.AreSame(cause, exception.InnerException);
    }

    [TestMethod]
    [DataRow(false, "Expected hard link 'added-link-0000000.txt' on record 6 after catch-up.")]
    [DataRow(true, "Removed hard link 'link-0001.dat' on record 6 survived catch-up.")]
    public void LinkPlan_Verify_IdentifiesAnUnappliedLinkChange(bool startsWithLink, string expected)
    {
        var plan = CatchUpLinkPlan.Build(1, startsWithLink ? new SyntheticLinkOptions(1, 1) : default,
            hardLinkShare: 1);
        using var scan = plan.OpenScan();
        using var block = TestBlocks.Create(producer: ProducerKind.Mft, rootRow: 5);
        MftBlockScan.WriteToBlock(block, new BlockStamp(BenchmarkRunner.CatchUpStart, new FakeTimeProvider()),
            scan, new MftScanOptions(), default, TestContext.CancellationToken);

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => plan.Verify(block));

        Assert.AreEqual(expected, failure.Message);
    }

    [TestMethod]
    public async Task CatchUpVolumeAccess_WatchVolume_UnexpectedStartCursor_Throws()
    {
        var batches = BenchmarkRunner.MakeCatchUpBatches(1);
        var fixture = new BenchmarkRunner.CatchUpVolumeAccess(
            BenchmarkRunner.MakeCatchUpScan(1), batches, batches[^1].Cursor);
        var wrongStart = BenchmarkRunner.CatchUpStart with { NextUsn = BenchmarkRunner.CatchUpStart.NextUsn + 1 };

        await using var enumerator = fixture
            .WatchVolume(new VolumeKey('T'), wrongStart, new RecordingOperationReporter(), TestContext.CancellationToken)
            .GetAsyncEnumerator(TestContext.CancellationToken);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await enumerator.MoveNextAsync());
    }

    [TestMethod]
    public async Task CatchUpVolumeAccess_Verify_RejectsMissingBlockStaleCursorAndUnexpectedRowName()
    {
        var batches = BenchmarkRunner.MakeCatchUpBatches(1);
        var fixture = new BenchmarkRunner.CatchUpVolumeAccess(
            BenchmarkRunner.MakeCatchUpScan(1), batches, batches[^1].Cursor);

        var clock = new FakeTimeProvider();
        await using var empty = await FileIndex.OpenAsync(
            SyntheticVolumeFacts.ApplyPresence(SyntheticVolumeFacts.Apply(new FileIndexOptions
            {
                Root = new VolumeKey('T'),
                CacheDirectory = "memory",
                CacheMode = CacheMode.ExistingOnly,
                BlockStore = new MemoryBlockStore(clock),
                TimeProvider = clock
            }, 42), isRootPresent: true),
            TestContext.CancellationToken);
        Assert.IsNull(empty.CurrentBlock);
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Verify(empty));

        var scan = new LocalMftBlockProducer(clock,
                volumeAccess: fixture with { Tip = BenchmarkRunner.CatchUpStart })
            .CreateIndexSource();
        await using var index = await FileIndex.OpenAsync(
            SyntheticVolumeFacts.ApplyPresence(SyntheticVolumeFacts.Apply(new FileIndexOptions
            {
                Root = new VolumeKey('T'),
                CacheDirectory = "memory",
                CacheMode = CacheMode.Persistent,
                BlockStore = new MemoryBlockStore(clock),
                MftSource = scan,
                TimeProvider = clock
            }, 42), isRootPresent: true),
            TestContext.CancellationToken);
        Assert.AreEqual(RootState.Ready, index.Status.State);

        var cursorMismatch = Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Verify(index));
        Assert.Contains("tip", cursorMismatch.Message);

        var nameMismatch = Assert.ThrowsExactly<InvalidOperationException>(
            () => (fixture with { Tip = BenchmarkRunner.CatchUpStart }).Verify(index));
        Assert.Contains("unexpected name", nameMismatch.Message);
    }
}
