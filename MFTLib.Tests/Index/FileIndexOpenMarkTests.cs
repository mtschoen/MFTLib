using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.WatchGrowthFixture;

namespace MFTLib.Tests.Index;

/// <summary>
///     The open mark of a block that holds every name, over an index's life: set by the first batch it applies, cleared
///     when the index closes, and trusted only under the boot that set it.
/// </summary>
[TestClass]
public sealed class FileIndexOpenMarkTests : IndexTreeTestBase
{
    static readonly int OpenMarkOffset = Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.OpenBootIdentity)).ToInt32();

    protected override bool UsesMemoryTree => true;

    // The mark is about what the file holds.
    protected override bool UsesDiskCache => true;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    Task<WatchGrowthFixture> OpenAsync(string? cacheDirectory = null) => WatchGrowthFixture.OpenAsync(
        cacheDirectory ?? CacheDirectoryPath, TreeRoot, UniqueVolumeSerial, SmallCapacities with { LinkCapacity = 16 },
        directorySource: MemoryTree,
        cancellationToken: TestContext.CancellationToken);

    static UsnJournalEntry Link(string name, long usn) => JournalEntries.Create(WatchGrowthFixture.FileRow, usn, name,
        UsnReason.HardLinkChange | UsnReason.Close, FileAttributes.Archive, DirectoryRow, sequenceNumber: 1);

    [TestMethod]
    public async Task TheFirstBatchMarksTheBlock_AndClosingTheIndexClearsIt()
    {
        await using (var fixture = await OpenAsync())
        {
            Assert.AreEqual(0ul, fixture.Block.Header.OpenBootIdentity);

            var changes = await fixture.ApplyAsync(5000, Link("link.txt", 4100));

            Assert.AreEqual(FileChangeKind.Created, changes.Single().Kind);
            Assert.AreEqual(BootIdentity.Current, fixture.Block.Header.OpenBootIdentity);
        }

        await using var reopened = await OpenAsync();

        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, reopened.Index.Status.Block!.Origin);
        Assert.AreEqual(0ul, reopened.Block.Header.OpenBootIdentity);
        Assert.AreEqual(1u, reopened.Block.LinkRowCount);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "killed, same boot")]
    [DataRow(true, DisplayName = "left open by another boot")]
    public async Task ABlockLeftOpen_IsAdoptedUnderItsOwnBootOnly(bool isAnotherBoot)
    {
        using var killed = new TempDirectory("mftlib-open-mark");
        var snapshot = Path.Combine(killed.Path, "cache");
        await using (var fixture = await OpenAsync())
        {
            await fixture.ApplyAsync(5000, Link("link.txt", 4100));
            SnapshotCacheTo(CacheDirectoryPath, snapshot);
        }

        if (isAnotherBoot)
        {
            await using var file = new FileStream(CanonicalPathIn(snapshot, UniqueVolumeSerial), FileMode.Open, FileAccess.Write);
            file.Position = OpenMarkOffset;
            await file.WriteAsync(BitConverter.GetBytes(BootIdentity.Current ^ 2), TestContext.CancellationToken);
        }

        await using var reopened = await OpenAsync(snapshot);

        // A machine that cannot name its boot trusts no marked block.
        var isRejected = isAnotherBoot || BootIdentity.Current == BootIdentity.Unknown;
        Assert.AreEqual(isRejected ? BlockOrigin.ProducedByScan : BlockOrigin.WarmStartedFromCache,
            reopened.Index.Status.Block!.Origin);
        Assert.AreEqual(isRejected ? 0u : 1u, reopened.Block.LinkRowCount);
    }

    [TestMethod]
    public async Task AFileWithOneName_AlsoMarksTheBlockBeforeARename()
    {
        await using var fixture = await OpenAsync();

        await fixture.ApplyAsync(5000, JournalEntries.Create(WatchGrowthFixture.FileRow, 4100, "renamed.txt",
            UsnReason.RenameNewName | UsnReason.Close, FileAttributes.Archive, RootRow, sequenceNumber: 1));

        Assert.AreEqual(BootIdentity.Current, fixture.Block.Header.OpenBootIdentity);
    }

    [TestMethod]
    public async Task UnexpectedCloseCommitFailure_ReleasesMappingAndOwnerBeforePropagating()
    {
        var fixture = await OpenAsync();
        var block = fixture.Block;
        var unmapped = false;
        try
        {
            await fixture.ApplyAsync(5000, Link("link.txt", 4100));
            block.Hooks._viewReleased = _ => unmapped = true;
            block.Hooks._flushFile = () => throw new InvalidOperationException("commit failure");
            var release = fixture.DisposeAsync().AsTask();
            var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => release);
            Assert.AreEqual("commit failure", failure.Message);
            using var owner = BlockOwnerLock.TryAcquire(CanonicalPathIn(CacheDirectoryPath, UniqueVolumeSerial));
            Assert.IsNotNull(owner);
            Assert.IsTrue(unmapped, "The failed clean-close commit must still release the view.");
        }
        finally
        {
            block.Dispose();
        }
    }

    [TestMethod]
    public async Task ACloseThatCannotWriteTheBlockOut_KeepsTheMarkAndSaysSo()
    {
        var fixture = await OpenAsync();
        try
        {
            await fixture.ApplyAsync(5000, Link("link.txt", 4100));
            fixture.Block.Hooks._flushFile = () => throw new IOException("The disk is gone.");
        }
        finally
        {
            await fixture.DisposeAsync();
        }

        Assert.IsTrue(fixture.DiagnosticsLines.Any(line => line.Contains("stays marked open", StringComparison.Ordinal)));
        var stored = await File.ReadAllBytesAsync(CanonicalPathIn(CacheDirectoryPath, UniqueVolumeSerial), TestContext.CancellationToken);
        Assert.AreEqual(BootIdentity.Current, BitConverter.ToUInt64(stored, OpenMarkOffset));
    }

    [TestMethod]
    public async Task AHardLinkRecordOfAFileWithNoRow_IsReportedToDiagnostics()
    {
        await using var fixture = await OpenAsync();

        var changes = await fixture.ApplyAsync(5000, JournalEntries.Create(20, 4100, "unknown.txt",
            UsnReason.HardLinkChange | UsnReason.Close, FileAttributes.Archive, RootRow, sequenceNumber: 1));

        Assert.IsEmpty(changes);
        Assert.Contains("Skipped 1 hard-link journal records of files the index has no row for.", fixture.DiagnosticsLines);
    }
}
