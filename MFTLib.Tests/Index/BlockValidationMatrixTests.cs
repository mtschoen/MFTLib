using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class BlockValidationMatrixTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    // Real-file validation: the tests rewrite and truncate the block file's bytes.
    protected override bool UsesDiskCache => true;

    FileIndexOptions Options(ulong volumeSerial = 0x0BADF00D) =>
        Fixture.Options(volumeSerial: volumeSerial);

    string BlockPath(ulong volumeSerial = 0x0BADF00D)
    {
        return TestBlocks.CanonicalPath(CacheDirectoryPath, new VolumeKey('T'), volumeSerial);
    }

    async Task SeedCacheAsync()
    {
        await using var index = await FileIndex.OpenAsync(Options(), CancellationToken.None);
    }

    /// <summary>
    ///     The open deletes the cached block for <paramref name="expectedRejection" />, which its
    ///     diagnostics name, and cold-scans the root.
    /// </summary>
    static async Task AssertColdScansAsync(FileIndexOptions options, BlockValidationResult expectedRejection)
    {
        var diagnostics = new List<string>();
        await using var index = await FileIndex.OpenAsync(options with { Diagnostics = diagnostics.Add },
            CancellationToken.None);
        Assert.Contains(line => line.Contains($"cache validation failed: {expectedRejection}"), diagnostics,
            $"the rejection reason {expectedRejection} is logged");
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(BlockOrigin.ProducedByScan, index.Status.Block!.Origin);
        Assert.IsGreaterThanOrEqualTo(3u, index.HeaderOf().RowCount);
    }

    [TestMethod]
    public async Task CorruptedMagic_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        bytes[0] = 0x00;
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongMagic);
    }

    [TestMethod]
    public async Task WrongFormatVersion_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        BitConverter.GetBytes(BlockLayout.FormatVersion + 1).CopyTo(bytes, 4);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongFormatVersion);
    }

    [TestMethod]
    public async Task FormatVersionTwelve_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        BitConverter.GetBytes(12u).CopyTo(bytes, 4);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongFormatVersion);
    }

    [TestMethod]
    public async Task MissingCompleteFlag_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        BitConverter.GetBytes((uint)BlockFlags.None).CopyTo(bytes, 12);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.Incomplete);
    }

    /// <summary>
    ///     Patches the volume serial field inside the block already sitting at its canonical
    ///     cache path (rather than opening with a differently configured serial, which would
    ///     point at a different cache file name and never exercise this rejection at all) and
    ///     reopens with the volume's original serial, so the header's serial no longer matches
    ///     what the caller expects. Only the upper half changes, so the lower 32 bits still match.
    /// </summary>
    [TestMethod]
    public async Task WrongVolumeSerial_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        BitConverter.GetBytes(0x99999999u).CopyTo(bytes, 20);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongVolumeSerial);
    }

    /// <summary>
    ///     Two volumes whose serials share the lower 32 bits, as an <c>ntfsclone --new-half-serial</c> clone and its
    ///     source do: the clone's open never adopts the source's block, even under the clone's own name.
    /// </summary>
    [TestMethod]
    public async Task SerialDifferingOnlyInTheUpperHalf_ColdScans()
    {
        const ulong source = 0x1111_2222_0BAD_F00D;
        const ulong clone = 0x3333_4444_0BAD_F00D;
        await using (await FileIndex.OpenAsync(Options(source), CancellationToken.None))
        {
        }

        Assert.AreNotEqual(BlockPath(source), BlockPath(clone));
        File.Copy(BlockPath(source), BlockPath(clone));

        await AssertColdScansAsync(Options(clone), BlockValidationResult.WrongVolumeSerial);
    }

    [TestMethod]
    public async Task TruncatedBlock_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        await File.WriteAllBytesAsync(BlockPath(), [.. bytes.AsSpan(0, BlockLayout.PageSize)], TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.InconsistentRegions);
    }

    [TestMethod]
    public async Task NamePoolUsedBelowTheEntryCount_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        const int namePoolUsedOffset = 40;
        BitConverter.GetBytes(0u).CopyTo(bytes, namePoolUsedOffset);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.InvalidNameDescriptor);
    }

    [TestMethod]
    public async Task ScanTimestampOutsideDateTimeRange_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        const int scanTimestampOffset = 24;
        BitConverter.GetBytes(long.MaxValue).CopyTo(bytes, scanTimestampOffset);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.InconsistentRegions);
    }

    /// <summary>
    ///     A version 13 block carries the five retired region offsets in its 172-byte header, so its live counts,
    ///     cache tag, scan shape, root row and root key text sit at the old offsets: the version check rejects it and
    ///     the root cold-scans.
    /// </summary>
    [TestMethod]
    public async Task FormatVersionThirteen_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        BitConverter.GetBytes(13u).CopyTo(bytes, 4);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongFormatVersion);
    }

    /// <summary>
    ///     A version 14 block can hold an unrepresentable last-write time as a known value, so the version check
    ///     rejects it and the root cold-scans.
    /// </summary>
    [TestMethod]
    public async Task FormatVersionFourteen_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        BitConverter.GetBytes(14u).CopyTo(bytes, 4);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongFormatVersion);
    }

    /// <summary>
    ///     A version 15 block has no link region and its root key text sits at the old offset, so the version check
    ///     rejects it and the root cold-scans.
    /// </summary>
    [TestMethod]
    public async Task FormatVersionFifteen_ColdScans()
    {
        await SeedCacheAsync();
        var bytes = await File.ReadAllBytesAsync(BlockPath(), TestContext.CancellationToken);
        BitConverter.GetBytes(15u).CopyTo(bytes, 4);
        await File.WriteAllBytesAsync(BlockPath(), bytes, TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongFormatVersion);
    }

    // Resolves to the same reason as CorruptedMagic: BlockFile.Open rejects any file shorter
    // than the header page before it ever reads a magic value, so an empty file and a file with
    // a corrupted magic both surface as WrongMagic even though the underlying defect differs.
    [TestMethod]
    public async Task EmptyBlockFile_ColdScans()
    {
        await SeedCacheAsync();
        await File.WriteAllBytesAsync(BlockPath(), [], TestContext.CancellationToken);

        await AssertColdScansAsync(Options(), BlockValidationResult.WrongMagic);
    }

    /// <summary>
    ///     A walk block passes the header checks but its root row names a name entry the block never published:
    ///     the root's stored directory cannot be read, so the open discards the block and cold-scans.
    /// </summary>
    [TestMethod]
    public async Task WalkRootRowNamingAnUnpublishedEntry_ColdScans()
    {
        await SeedCacheAsync();
        PointRootRowPastThePublishedNames();

        await AssertColdScansAsync(Options(), BlockValidationResult.InvalidNameDescriptor);
    }

    void PointRootRowPastThePublishedNames()
    {
        using var block = BlockFile.OpenCanonical(CacheStore, BlockPath(), 0x0BADF00D, out var validation)
                          ?? throw new AssertFailedException($"the seeded block did not open: {validation}");
        Assert.AreEqual(ProducerKind.Walk, block.Header.ProducerKind);
        using var access = block.TakeAccess();
        ref var root = ref block.Rows[0];
        FileRow.WriteDescriptorWord(ref root, block.NameEntryCount + 1, FileRow.DescriptorFlags(FileRow.ReadDescriptorWord(in root)));
    }

    [TestMethod]
    public async Task WrongRootDirectory_ColdScans()
    {
        await SeedCacheAsync();
        var differentTree = AddMemoryTree();
        var differentTreeRoot = differentTree.RootPath;
        differentTree.AddFile(Path.Combine(differentTreeRoot, "Documents", "readme.md"), length: 5);
        var options = new FileIndexOptions
        {

            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            DirectorySource = differentTree
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), differentTreeRoot, 0x0BADF00D, ProducerKind.Walk));

        await AssertColdScansAsync(options, BlockValidationResult.WrongRootDirectory);
    }

    public TestContext TestContext { get; set; } = null!;
}
