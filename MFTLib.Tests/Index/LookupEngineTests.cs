using System.Diagnostics.CodeAnalysis;
using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
[SuppressMessage("Design", "CA1001",
    Justification = "Cleanup is [TestCleanup], the MSTest-idiomatic disposal path this test project uses " +
                    "throughout rather than IDisposable on the test class itself.")]
public class LookupEngineTests
{
    static readonly DateTime Moment = new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc);

    SyntheticBlockBuilder _firstBuilder = null!;
    RootBlock _rootBlock = null!;

    [TestInitialize]
    public void Initialize()
    {
        _firstBuilder = new SyntheticBlockBuilder();
        var firstRoot = _firstBuilder.AddRoot();
        var documents = _firstBuilder.AddRow("Documents", firstRoot, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        _firstBuilder.AddRow("report.pdf", documents, RowFlags.InUse, 4096, Moment, sequenceNumber: 0);
        _firstBuilder.AddRow("readme.md", documents, RowFlags.InUse, 12, Moment, sequenceNumber: 0);
        _firstBuilder.Complete(Moment);

        var firstBlock = _firstBuilder.OpenForReading(out _)!;
        _rootBlock = new RootBlock(new VolumeKey('T'), firstBlock, rootDirectoryPath: TestRootDirectory.For('T'));
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _rootBlock.ReleaseNowAsync();
        _firstBuilder.Dispose();
    }

    [TestMethod]
    public void Find_RoundTripsWhateverPathEmits()
    {
        var report = LookupEngine.Find(PinnedRootBlock.Current(_rootBlock),
            Path.Combine(TestRootDirectory.For('T'), "Documents", "report.pdf"), cancellationToken: TestContext.CancellationToken)!.Value;

        var roundTripped = LookupEngine.Find(PinnedRootBlock.Current(_rootBlock), report.Path, cancellationToken: TestContext.CancellationToken);

        Assert.IsTrue(roundTripped.HasValue);
        Assert.AreEqual(report.Path, roundTripped.GetValueOrDefault().Path);
        Assert.AreEqual(report.RecordKey, roundTripped.GetValueOrDefault().RecordKey);
    }

    [TestMethod]
    public void Find_APathUnderNoIndexedRootReturnsNull()
    {
        Assert.IsNull(LookupEngine.Find(PinnedRootBlock.Current(_rootBlock),
            Path.Combine(TestRootDirectory.For('Z'), "Documents", "report.pdf"), cancellationToken: TestContext.CancellationToken));
        Assert.IsNull(LookupEngine.Find(PinnedRootBlock.Current(_rootBlock), "not-a-path", cancellationToken: TestContext.CancellationToken));
        Assert.IsNull(LookupEngine.Find(PinnedRootBlock.Current(_rootBlock), "", cancellationToken: TestContext.CancellationToken));
    }

    [TestMethod]
    public void Find_TheRootDirectoryItselfReturnsTheRootRow()
    {
        var entry = LookupEngine.Find(PinnedRootBlock.Current(_rootBlock), TestRootDirectory.For('T'), cancellationToken: TestContext.CancellationToken);

        Assert.IsTrue(entry.HasValue);
        Assert.AreEqual(TestRootDirectory.For('T'), entry.GetValueOrDefault().Path);
    }

    [TestMethod]
    public void Find_ResolvesAFullPathToItsEntry()
    {
        var entry = LookupEngine.Find(PinnedRootBlock.Current(_rootBlock), Path.Combine(TestRootDirectory.For('T'), "Documents", "report.pdf"), cancellationToken: TestContext.CancellationToken);
        Assert.IsTrue(entry.HasValue);
        Assert.AreEqual("report.pdf", entry.GetValueOrDefault().Name);
        Assert.AreEqual(4096L, entry.GetValueOrDefault().Size);
    }

    [TestMethod]
    public void Find_MissingSegmentReturnsNull()
    {
        Assert.IsNull(LookupEngine.Find(PinnedRootBlock.Current(_rootBlock), Path.Combine(TestRootDirectory.For('T'), "Documents", "nothing.txt"), cancellationToken: TestContext.CancellationToken));
        Assert.IsNull(LookupEngine.Find(PinnedRootBlock.Current(_rootBlock), Path.Combine(TestRootDirectory.For('T'), "Nowhere", "report.pdf"), cancellationToken: TestContext.CancellationToken));
    }

    [TestMethod]
    public void SearchExact_IsAnExactNameMatchNotASubstring()
    {
        Assert.IsEmpty(SearchEngine.Search(PinnedRootBlock.Current(_rootBlock), new SearchQuery("readme", NameMatchMode.Exact), admittedViewRow: null, cancellationToken: TestContext.CancellationToken));
        Assert.HasCount(1, SearchEngine.Search(PinnedRootBlock.Current(_rootBlock), new SearchQuery("README.MD", NameMatchMode.Exact), admittedViewRow: null, cancellationToken: TestContext.CancellationToken));
        Assert.IsEmpty(SearchEngine.Search(PinnedRootBlock.Current(_rootBlock), new SearchQuery("README.MD", NameMatchMode.Exact) { CaseSensitive = true }, admittedViewRow: null, cancellationToken: TestContext.CancellationToken));
    }

    [TestMethod]
    public void Root_ReturnsTheRootRoot()
    {
        Assert.AreEqual(TestRootDirectory.For('T'), LookupEngine.RootEntry(PinnedRootBlock.Current(_rootBlock), admittedViewRow: null, cancellationToken: TestContext.CancellationToken).Path);
    }

    [TestMethod]
    public async Task RootAndFind_UseTheRootRowDeclaredByTheBlockHeader()
    {
        using var builder = new SyntheticBlockBuilder('V');
        for (var metadataRow = 0u; metadataRow < 5; metadataRow++)
        {
            builder.AddRow($"metadata-{metadataRow}", metadataRow, RowFlags.InUse, 0, Moment, sequenceNumber: 0);
        }

        var rootRow = builder.AddRow("", 5, RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        var documentsRow = builder.AddRow("Documents", rootRow,
            RowFlags.InUse | RowFlags.Directory, 0, Moment, sequenceNumber: 0);
        builder.AddRow("report.pdf", documentsRow, RowFlags.InUse, 4096, Moment, sequenceNumber: 0);
        builder.MutateHeader((ref header) => header.RootRow = rootRow);
        builder.Complete(Moment);

        var block = builder.OpenForReading(out var validation)!;
        Assert.IsNull(validation);
        var rootBlock = new RootBlock(new VolumeKey('V'), block, rootDirectoryPath: TestRootDirectory.For('V'));
        try
        {
            Assert.AreEqual(rootRow, LookupEngine.RootEntry(PinnedRootBlock.Current(rootBlock), admittedViewRow: null, cancellationToken: TestContext.CancellationToken).RowIndex);
            var entry = LookupEngine.Find(PinnedRootBlock.Current(rootBlock), Path.Combine(TestRootDirectory.For('V'), "Documents", "report.pdf"), cancellationToken: TestContext.CancellationToken);
            Assert.IsTrue(entry.HasValue);
            Assert.AreEqual("report.pdf", entry.GetValueOrDefault().Name);
        }
        finally
        {
            await rootBlock.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void Root_UsesTheHeaderRootRow_NotRowZero()
    {
        using var builder = SyntheticBlockBuilder.MftShaped();
        using var block = builder.OpenForReading(out var validation)!;
        Assert.IsNull(validation);
        var rootBlock = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));

        var root = LookupEngine.RootEntry(PinnedRootBlock.Current(rootBlock), admittedViewRow: null, cancellationToken: TestContext.CancellationToken);

        Assert.AreEqual(5u, root.RowIndex);
    }

    [TestMethod]
    public void Find_DescendsFromTheHeaderRootRow_NotRowZero()
    {
        using var builder = SyntheticBlockBuilder.MftShaped();
        using var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'));

        var found = LookupEngine.Find(PinnedRootBlock.Current(rootBlock), Path.Combine(TestRootDirectory.For('T'), "documents", "notes.txt"), cancellationToken: TestContext.CancellationToken);

        Assert.IsNotNull(found);
        Assert.AreEqual("notes.txt", found.Value.Name);
        Assert.AreEqual(99L, found.Value.Size);
    }

    /// <summary>
    ///     The sequential reference the partitioned scan is held to: rows ascending within the block.
    /// </summary>
    static List<FileEntry> SequentialExactName(RootBlock rootBlock, string name, bool caseSensitive)
    {
        var reference = new List<FileEntry>();
        var block = rootBlock.Block;
        var rows = block.Rows;
        var rowCount = block.Header.RowCount;
        for (var rowIndex = 0u; rowIndex < rowCount; rowIndex++)
        {
            ref readonly var row = ref rows[(int)rowIndex];
            if (row.IsInUse && !row.IsDeleted &&
                NameMatching.EqualsName(NamePool.ReadRowName(block, rowIndex).ToString(), name, caseSensitive))
            {
                reference.Add(FileEntry.Create(rootBlock, rowIndex));
            }
        }

        return reference;
    }

    [TestMethod]
    public async Task SearchExact_WithFewCandidates_MatchesTheSequentialScanExactly()
    {
        const int fileCount = (int)ScanPartitioning.SingleThreadedRowThreshold + 1024;
        using var builder = new SyntheticBlockBuilder(slotCapacity: (uint)fileCount + 8,
            namePoolCapacity: (uint)fileCount * 32);
        var root = builder.AddRoot();
        for (var index = 0; index < fileCount; index++)
        {
            builder.AddRow($"file{index}.dat", root, RowFlags.InUse, index, Moment,
                sequenceNumber: 0);
        }

        foreach (var needleRow in new[] { 100u, 16000u, 33000u })
        {
            builder.AddRowAt(needleRow, "needle.txt",
                new RowColumns(root, RowFlags.InUse, 0, 1, Moment.Ticks, SequenceNumber: 0));
        }

        builder.Complete(Moment);
        var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey('T'), block);
        try
        {
            var partitioned = SearchEngine.Search(PinnedRootBlock.Current(rootBlock), new SearchQuery("needle.txt", NameMatchMode.Exact), admittedViewRow: null, cancellationToken: TestContext.CancellationToken);
            var reference = SequentialExactName(rootBlock, "needle.txt", caseSensitive: false);

            Assert.HasCount(3, partitioned);
            Assert.AreSequenceEqual(
                [("T", 100u), ("T", 16000u), ("T", 33000u)], [.. partitioned.Select(entry => (entry.RecordKey.Root.ToString(), entry.RowIndex))]);
            Assert.AreSequenceEqual(
                [.. reference.Select(entry => (entry.RecordKey.Root, entry.RowIndex))], [.. partitioned.Select(entry => (entry.RecordKey.Root, entry.RowIndex))]);
        }
        finally
        {
            await rootBlock.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task SearchExact_WithMoreCandidatesThanTheParallelThreshold_MatchesTheSequentialScanInAscendingRowOrder()
    {
        const int sharedCount = PostingCandidates.ParallelVerificationThreshold + 1024;
        using var builder = new SyntheticBlockBuilder(slotCapacity: sharedCount + 8, namePoolCapacity: 4096);
        var root = builder.AddRoot();
        for (var index = 0; index < sharedCount; index++)
        {
            // Tombstones and unused rows stay candidates. The tombstones at the tail also make the
            // last partition merge smaller than the earlier ones.
            var flags = index % 1000 == 0 || index >= sharedCount - 257 ? RowFlags.InUse | RowFlags.Tombstone
                : index % 777 == 0 ? RowFlags.None
                : RowFlags.InUse;
            builder.AddRow("shared.dat", root, flags, index, Moment, sequenceNumber: 0);
        }

        builder.Complete(Moment);
        var block = builder.OpenForReading(out _)!;
        var rootBlock = new RootBlock(new VolumeKey('T'), block);
        try
        {
            var found = SearchEngine.Search(PinnedRootBlock.Current(rootBlock),
                new SearchQuery("shared.dat", NameMatchMode.Exact), admittedViewRow: null, cancellationToken: TestContext.CancellationToken);
            var reference = SequentialExactName(rootBlock, "shared.dat", caseSensitive: false);

            Assert.IsGreaterThan(0, reference.Count);
            Assert.IsLessThan(sharedCount, reference.Count);
            Assert.AreSequenceEqual(
                [.. reference.Select(entry => entry.RowIndex)], [.. found.Select(entry => entry.RowIndex)]);
            Assert.IsTrue(found.Select(entry => entry.RowIndex).SequenceEqual(found.Select(entry => entry.RowIndex).Order()),
                "results stay in ascending row order across the partitions");
            Assert.AreEqual(found.Count, found.Capacity, "the partition merge reserves the result once");
        }
        finally
        {
            await rootBlock.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void SearchExact_WithACancelledToken_ThrowsOperationCanceled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var token = cancellation.Token;

        Assert.ThrowsExactly<OperationCanceledException>(
            () => SearchEngine.Search(PinnedRootBlock.Current(_rootBlock), new SearchQuery("needle.txt", NameMatchMode.Exact), admittedViewRow: null, cancellationToken: token));
    }

    [TestMethod]
    public async Task SearchExact_OverAnEmptyRootBlock_ReturnsNoResults()
    {
        using var builder = new SyntheticBlockBuilder('Y');
        var rootBlock = new RootBlock(new VolumeKey('Y'), builder.OpenForWriting());
        try
        {
            Assert.AreEqual(0u, builder.OpenForWriting().Header.RowCount);
            Assert.IsEmpty(SearchEngine.Search(PinnedRootBlock.Current(rootBlock), new SearchQuery("needle.txt", NameMatchMode.Exact), admittedViewRow: null, cancellationToken: TestContext.CancellationToken));
        }
        finally
        {
            await rootBlock.ReleaseNowAsync();
        }
    }

    public TestContext TestContext { get; set; } = null!;
}
