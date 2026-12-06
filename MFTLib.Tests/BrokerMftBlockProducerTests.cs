using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public class BrokerMftBlockProducerTests : BrokerBlockTestBase
{
    [TestMethod]
    public async Task Produce_AdoptsClientBlockAndReleasesOnlySectionLifetime()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation,
            ReadJournal = CatchUpSources.ToTip(AdvancedCursor, JournalEntries.Create(20, 12400, "file.txt"))
        }));
        var request = Target();

        var (block, skippedRecordCount) = await ProduceAsync(broker.Process, request).WaitAsync(HangGuard, TestContext.CancellationToken);

        var section = broker.Sections.Single();
        Assert.AreSame(section.Block, block);
        Assert.AreEqual(request.BlockPath, block.Path);
        Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(request.BlockPath),
            "Windows keeps a delete-on-close block's directory entry while it is open; other platforms unlink it at creation");
        Assert.IsTrue(block.Header.IsComplete);
        Assert.AreEqual(ProducerKind.Mft, block.Header.ProducerKind);
        Assert.AreEqual(5u, block.Header.RootRow);
        Assert.AreEqual(123u, block.Header.VolumeSerial);
        Assert.AreEqual(ArmedCursor.JournalIdentifier, block.Header.UsnJournalIdentifier);
        Assert.AreEqual(ArmedCursor.NextUsn, block.Header.UsnNextUsn);
        Assert.AreEqual(0u, skippedRecordCount);
        Assert.IsFalse(block.Header.IsCapacityExhausted);
        Assert.AreEqual("file.txt", NamePool.ReadRowName(block, 20).ToString());
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        Assert.AreEqual(21u, block.Header.RowCount);
        Assert.AreEqual(9u, block.Header.NamePoolUsed);
        Assert.AreEqual(21u, block.RowCount, "the client adopts the cursors the broker published");
        Assert.AreEqual(9u, block.NamePoolUsed, "the client adopts the cursors the broker published");

        await broker.Process.DisposeAsync().AsTask().WaitAsync(HangGuard, TestContext.CancellationToken);
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        Assert.IsTrue(block.Header.IsComplete);
        var path = block.Path;
        block.Dispose();
        Assert.IsFalse(File.Exists(path), "the block the producer returns is delete-on-close");
    }

    [TestMethod]
    [DataRow("Declined", MftUnavailableReason.ElevationDeclined)]
    [DataRow("Timeout", MftUnavailableReason.BrokerUnavailable)]
    [DataRow("Ended", MftUnavailableReason.BrokerUnavailable)]
    public async Task Produce_AConnectFailureIsAnEligibilityReason(string failure, MftUnavailableReason expected)
    {
        Exception connectFailure = failure switch
        {
            "Declined" => new BrokerLaunchDeclinedException("Failed to launch the elevated broker."),
            "Timeout" => new TimeoutException("The broker never connected."),
            _ => new BrokerEndedException("The elevated broker process for this session has ended.")
        };
        var source = new BrokerMftBlockProducer(_ => Task.FromException<BrokerProcess>(connectFailure)).CreateIndexSource();

        var exception = await Assert.ThrowsExactlyAsync<MftUnavailableException>(
            () => source.Producer(Target(), TestContext.CancellationToken));

        Assert.AreEqual(expected, exception.Reason);
        Assert.AreSame(connectFailure, exception.InnerException);
    }

    [TestMethod]
    public async Task Produce_AnIOExceptionFromConnectPropagatesUnchanged()
    {
        var failure = new IOException("the pipe broke");
        var source = new BrokerMftBlockProducer(_ => Task.FromException<BrokerProcess>(failure)).CreateIndexSource();

        var thrown = await Assert.ThrowsExactlyAsync<IOException>(
            () => source.Producer(Target(), TestContext.CancellationToken));

        Assert.AreSame(failure, thrown);
    }

    [TestMethod]
    [DataRow("Incomplete")]
    [DataRow("WrongVolumeSerial")]
    [DataRow("ProducerKind")]
    [DataRow("InconsistentRegions")]
    [DataRow("cursor next usn")]
    [DataRow("cursor journal id")]
    public async Task Open_RejectsInvalidHeaderAndDisposesBlock(string check)
    {
        await using var broker = CreateBrokerChangingBlock(block =>
        {
            switch (check)
            {
                case "Incomplete": block.Header.Flags &= ~BlockFlags.Complete; break;
                case "WrongVolumeSerial": block.Header.VolumeSerial++; break;
                case "ProducerKind": block.Header.ProducerKind = ProducerKind.Enumeration; break;
                case "InconsistentRegions": block.Header.RowCount = 0; break; // Published postings still refer to rows.
                case "cursor next usn": block.Header.UsnNextUsn++; break;
                case "cursor journal id": block.Header.UsnJournalIdentifier++; break;
            }
        });
        await AssertOpenRejectedAsync(broker, check.StartsWith("cursor ", StringComparison.Ordinal) ? "journal cursor" : check);
    }

    [TestMethod]
    public async Task Open_RejectsAnEmptyBrokerScan()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => SmallVolume,
            ScanVolume = (_, _, _, _, _, _) => []
        }));
        await AssertOpenRejectedAsync(broker, "RowCount");
    }

    [TestMethod]
    public async Task Produce_PublishedCapacityDiffersFromTheClientBlock_FailsAndDisposesBlock()
    {
        // A header that shrinks the slot capacity still fits the file, so only the client's own
        // capacities expose it.
        await using var broker = CreateBrokerChangingBlock(block =>
        {
            ref var header = ref block.Header;
            header.SlotCapacity = header.RowCount;
        });
        var request = Target();

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => ProduceAsync(broker.Process, request).WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.Contains(nameof(BlockValidationResult.InconsistentRegions), exception.Message);
        var section = broker.Sections.Single();
        BlockFileAssertions.IsDisposed(section.Block);
        Assert.IsFalse(File.Exists(request.BlockPath));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "returned block")]
    [DataRow(true, DisplayName = "name-pool growth candidate")]
    public async Task Open_MismatchedCacheTagFailsWithoutAnotherScan(bool exhaustNamePool)
    {
        var requested = new CacheTag("GITW", 7);
        var stored = new CacheTag("FILE", 1);
        await using var broker = CreateBrokerChangingBlock(block =>
        {
            Assert.AreEqual(exhaustNamePool, BlockLayout.RetryGrowsCapacity(in block.Header));
            block.Header.CacheTagFourCc = stored.PackedFourCc;
            block.Header.CacheTagVersion = stored.Version;
        }, scanVolume: exhaustNamePool ? (_, _, _, _, _, _) => DistinctNameBatches() : null,
            queryVolumeInfo: _ => SmallVolume);

        await AssertOpenRejectedAsync(broker, "cache tag", requested);
    }

    [TestMethod]
    public async Task Produce_BrokerErrorIsReportedAndPendingBlockDisposed()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation,
            ScanVolume = (_, _, _, _, _, _) =>
                throw new IOException("batch failed")
        }));
        var request = Target();

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => ProduceAsync(broker.Process, request).WaitAsync(HangGuard, TestContext.CancellationToken));

        // The per-volume error reaches the caller as this exception.
        Assert.Contains("batch failed", exception.Message);
        var section = broker.Sections.Single();
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        BlockFileAssertions.IsDisposed(section.Block);
    }

    [TestMethod]
    public async Task ProduceAsync_ForwardsBrokerProgressOntoTheIndexProgressChannel()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation
        }));
        var samples = new List<IndexScanProgress>();
        var request = Target() with { Progress = new SynchronousProgress<IndexScanProgress>(samples.Add) };

        var result = await ProduceAsync(broker.Process, request).WaitAsync(HangGuard, TestContext.CancellationToken);
        result.Block.Dispose();

        Assert.IsNotEmpty(samples, "the broker reported no progress to the index channel");
        Assert.IsTrue(samples.All(sample => sample.Root == new VolumeKey('C')));
        Assert.Contains(sample => sample.Phase == IndexScanPhase.Indexing, samples);
        Assert.IsTrue(samples.All(sample => sample.ExpectedRowCount is null || sample.ExpectedRowCount.Value >= sample.WrittenRowCount),
            "when present, total rows should not be less than rows written");
    }

    [TestMethod]
    public async Task ProduceAsync_WithoutRequestProgressChannel_CompletesUsableBlock()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation
        }));

        var result = await ProduceAsync(broker.Process, Target()).WaitAsync(HangGuard, TestContext.CancellationToken);
        using var block = result.Block;

        Assert.IsTrue(block.Header.IsComplete);
        Assert.IsGreaterThan(0u, block.Header.RowCount);
    }

    [TestMethod]
    public async Task Produce_ReportsRecordsTheRowWriterCouldNotPlace()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation,
            ScanVolume = (_, _, _, _, _, _) =>
                [[BrokerHostFactory.Record(5, ".", 3), BrokerHostFactory.Record(20, "file.txt"), BrokerHostFactory.Record(21, ""), BrokerHostFactory.Record((ulong)uint.MaxValue + 1, "overflow")]]
        }));

        var result = await ProduceAsync(broker.Process, Target()).WaitAsync(HangGuard, TestContext.CancellationToken);
        using var block = result.Block;

        Assert.AreEqual(2u, result.SkippedRecordCount);
        Assert.AreEqual("file.txt", NamePool.ReadRowName(block, 20).ToString());
        Assert.IsFalse(block.Header.IsCapacityExhausted);
    }

    [TestMethod]
    public async Task Produce_ReportsCapacityExhaustionFlag()
    {
        await using var broker = CreateBrokerChangingBlock(block => block.Header.Flags |= BlockFlags.CapacityExhausted);

        var result = await ProduceAsync(broker.Process, Target()).WaitAsync(HangGuard, TestContext.CancellationToken);
        using var block = result.Block;

        Assert.IsTrue(result.Block.Header.IsCapacityExhausted);
    }

    // A small volume plans the minimum slot floor and 3 MB of name pool; 7000 distinct 255-unit names stored as UTF-16 need more.
    [TestMethod]
    public async Task Produce_WhenTheNamePoolRunsOut_ScansAgainIntoAGrownSectionAndPublishesAWholeBlock()
    {
        _ = DistinctNameBatchCache.Value;
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => SmallVolume,
            ScanVolume = (_, _, _, _, _, _) => DistinctNameBatches()
        }));
        var request = Target();

        var result = await ProduceAsync(broker.Process, request).WaitAsync(GrowthHangGuard, TestContext.CancellationToken);
        using var block = result.Block;

        Assert.IsFalse(block.Header.IsCapacityExhausted);
        Assert.AreEqual(DistinctNameRows + 6, block.Header.RowCount, "rows are indexed by record number, so the count is the last record number plus one");
        Assert.AreEqual(0u, result.SkippedRecordCount);
        Assert.HasCount(2, broker.Sections.All(), "the exhausted section is replaced by a second scan's section");
        Assert.IsTrue(broker.Sections.All().Any(section => ReferenceEquals(section.Block, block)));
        Assert.IsGreaterThan(MftBlockCapacity.Plan(SmallVolume, default).NamePoolCapacity,
            block.Header.NamePoolCapacity);
    }

    // Two scans hash about 13000 names of 255 units: 0.8 s alone under coverlet, but up to 10 s on a loaded Linux coverage
    // runner, all of it CPU in the scans, so the shared guard would fail a scan that is still progressing.
    static readonly TimeSpan GrowthHangGuard = TimeSpan.FromSeconds(60);

    const ulong DistinctNameRows = 7000;
    static readonly NtfsVolumeInformation SmallVolume = new(1024L * 1000, 1024);

    // Built once: records are immutable, and regenerating the long names per scan made the test time-bound by its data.
    // A non-ASCII name is stored as UTF-16, two bytes per unit, so the pool runs out after half the hashed characters an ASCII name needs.
    static readonly Lazy<IReadOnlyList<IReadOnlyList<MftRecord>>> DistinctNameBatchCache = new(() =>
    {
        var batches = new List<IReadOnlyList<MftRecord>> { new[] { BrokerHostFactory.Record(5, ".", 3) } };
        for (ulong start = 0; start < DistinctNameRows; start += 1000)
        {
            var batch = new List<MftRecord>();
            for (var offset = start; offset < start + 1000; offset++)
            {
                batch.Add(BrokerHostFactory.Record(6 + offset,
                    new string('\u03BB', 247) + offset.ToString("D8", System.Globalization.CultureInfo.InvariantCulture)));
            }

            batches.Add(batch);
        }

        return batches;
    });

    static IEnumerable<IReadOnlyList<MftRecord>> DistinctNameBatches() => DistinctNameBatchCache.Value;

    [TestMethod]
    public async Task Produce_PreservesRequestedCacheTagThroughHostCompletion()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation
        }));
        var tag = new CacheTag("GITW", 7);

        var result = await ProduceAsync(broker.Process, Target() with { CacheTag = tag }).WaitAsync(HangGuard, TestContext.CancellationToken);
        using var block = result.Block;

        Assert.AreEqual(tag, block.Header.CacheTag);
        Assert.IsTrue(block.Header.IsComplete);
        Assert.AreEqual(ArmedCursor.JournalIdentifier, block.Header.UsnJournalIdentifier);
        Assert.AreEqual(ArmedCursor.NextUsn, block.Header.UsnNextUsn);
    }

    [TestMethod]
    public void Constructor_WithoutConnectFunction_Throws()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new BrokerMftBlockProducer(null!));
    }

    [TestMethod]
    public async Task CreateIndexSource_CarriesTheProducerAndTheWatchSourceOfTheSameConnection()
    {
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => ArmedCursor,
            QueryVolumeInformation = _ => VolumeInformation
        }));

        var source = new BrokerMftBlockProducer(Connect(broker.Process)).CreateIndexSource();
        Assert.IsNotNull(source.WatchSource);
        var result = await source.Producer(Target(), CancellationToken.None).WaitAsync(HangGuard, TestContext.CancellationToken);
        using var block = result.Block;
        Assert.IsTrue(block.Header.IsComplete);
    }

    async Task AssertOpenRejectedAsync(InProcessBroker broker, string message, CacheTag cacheTag = default)
    {
        using var fixture = new IndexTreeFixture(seedDocuments: false);
        var options = fixture.Options(producer: ProducerSelection.MftOnly, cacheMode: CacheMode.Persistent) with
        {
            MftSource = new BrokerMftBlockProducer(Connect(broker.Process)).CreateIndexSource(),
            CacheTag = cacheTag
        };
        await using var index = await FileIndex.OpenAsync(options, TestContext.CancellationToken)
            .WaitAsync(GrowthHangGuard, TestContext.CancellationToken);

        var section = broker.Sections.Single();
        Assert.AreEqual(RootState.Failed, index.Status.State);
        Assert.AreEqual(RootFailureKind.ProducerFailed, index.Status.Failure?.Kind);
        Assert.Contains(message, index.Status.Failure!.Message);
        Assert.AreEqual(1, section.Lifetime.DisposeCount);
        BlockFileAssertions.IsDisposed(section.Block);
        Assert.IsFalse(File.Exists(section.Block.Path));
    }

    public TestContext TestContext { get; set; } = null!;
}
