using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The session's forwarded operations: GrowUsnJournalAsync and CreateIndexSource launch lazily through the session.
public partial class BrokerSessionTests
{
    [TestMethod]
    public async Task GrowUsnJournalAsync_LaunchesOnFirstUseAndForwardsTheRequest()
    {
        var received = new List<(VolumeKey Volume, long MaximumSize, long AllocationDelta, bool AllowAboveMaximumRecommendedSize)>();
        await using var handle = StartBroker((volume, target, allowAboveMaximumRecommendedSize) =>
        {
            received.Add((volume, target.MaximumSize, target.AllocationDelta, allowAboveMaximumRecommendedSize));
            return new UsnJournalGrowthResult
            {
                Outcome = UsnJournalGrowthOutcome.GrewAsRequested,
                RequestedMaximumSize = target.MaximumSize,
                MaximumRecommendedSize = 8L * 1024 * 1024 * 1024,
                JournalSettings = target
            };
        });
        var brokerProcess = handle.Process;
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromResult(brokerProcess);
        });

        var growth = await session.GrowUsnJournalAsync('c', new UsnJournalSettings { MaximumSize = 0x08000000, AllocationDelta = 0x01000000 }, CancellationToken.None)
            .WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(UsnJournalGrowthOutcome.GrewAsRequested, growth.Outcome);
        Assert.AreEqual(0x08000000L, growth.JournalSettings.MaximumSize);
        Assert.AreEqual(0x01000000L, growth.JournalSettings.AllocationDelta);
        Assert.AreEqual(1, launches);
        Assert.HasCount(1, received);
        Assert.AreEqual('C', received[0].Volume);
        Assert.AreEqual(0x08000000L, received[0].MaximumSize);
        Assert.AreEqual(0x01000000L, received[0].AllocationDelta);
        Assert.IsFalse(received[0].AllowAboveMaximumRecommendedSize);
    }

    [TestMethod]
    public async Task GrowUsnJournalAsync_DefaultVolume_DoesNotLaunch()
    {
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return new TaskCompletionSource<BrokerProcess>().Task;
        });

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            session.GrowUsnJournalAsync(default, new UsnJournalSettings { MaximumSize = 0x08000000, AllocationDelta = 0x01000000 }, CancellationToken.None));
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public async Task GrowUsnJournalAsync_AfterTheProcessEndedThrowsInvalidOperation()
    {
        await using var handle = StartBroker();
        var brokerProcess = handle.Process;
        await using var session = CreateSession(_ => Task.FromResult(brokerProcess));
        var process = await session.ConnectAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        handle.Crash();
        await process.Ended.WaitAsync(TestContext.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 0x08000000, AllocationDelta = 0x01000000 }, CancellationToken.None));
    }

    [TestMethod]
    public async Task CreateIndexSource_LaunchesNothingUntilAnIndexUsesIt()
    {
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return new TaskCompletionSource<BrokerProcess>().Task;
        });

        var plain = session.CreateIndexSource();
        var scanned = session.CreateIndexSource(new MftScanOptions());

        Assert.IsNotNull(plain);
        Assert.IsNotNull(scanned);
        Assert.AreEqual(0, launches);
    }

    [TestMethod]
    public async Task CreateIndexSource_OpensAnIndexThroughTheSessionsProcess()
    {
        using var cache = new TempDirectory("mftlib-session", create: false);
        using var roots = new TempDirectory("mftlib-session-roots");
        await using var handle = BrokerTestHarness.StartInProcess(new ScriptedBrokerVolumes
        {
            QueryJournalCursor = _ => new SyntheticJournalCursor(7, 1000),
            ScanVolume = _ =>
            [
                [
                    new SyntheticScanRecord
                    {
                        RecordNumber = 5, ParentRecordNumber = 5, FileName = ".", IsDirectory = true
                    }
                ]
            ]
        }, new FakeTimeProvider());
        var brokerProcess = handle.Process;
        var launches = 0;
        await using var session = CreateSession(_ =>
        {
            Interlocked.Increment(ref launches);
            return Task.FromResult(brokerProcess);
        });

        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {

            CacheDirectory = cache.Path,
            CacheMode = CacheMode.Disabled,
            MftSource = session.CreateIndexSource()
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('X'), roots.Path, 123)), CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(1, launches);
        Assert.AreEqual(RootState.Ready, index.Status.State);
    }
}
