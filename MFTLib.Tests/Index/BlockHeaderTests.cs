using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class BlockHeaderTests
{
    static BlockHeader ValidHeader()
    {
        return new BlockHeader
        {
            Magic = BlockLayout.Magic,
            FormatVersion = BlockLayout.FormatVersion,
            ProducerKind = ProducerKind.Walk,
            Flags = BlockFlags.Complete,
            VolumeSerial = 0xDEADBEEF,
            RootRow = 0,
            ScanTimestampTicks = new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc).Ticks,
            RowCount = 10,
            SlotCapacity = 100,
            NamePoolUsed = 40,
            NamePoolCapacity = 1000,
            UsnJournalIdentifier = 0,
            UsnNextUsn = 0,
            Generation = 1,
            NameEntryCount = 2,
            NameEntryCapacity = 100,
            DeltaCapacity = BlockLayout.ComputeDeltaCapacity(100),
            BucketCount = BlockLayout.ComputeBucketCount(100),
            LiveRowCount = 8
        };
    }

    static long ValidFileLength()
    {
        return BlockLayout.TotalBlockBytes(100, 100, BlockLayout.ComputeDeltaCapacity(100), 1000, 0);
    }

    [TestMethod]
    public void Header_IsExpectedSize()
    {
        Assert.AreEqual(BlockLayout.HeaderFieldBytes, Marshal.SizeOf<BlockHeader>());
    }

    [TestMethod]
    public void Header_EightByteFieldsAreEightByteAligned()
    {
        Assert.AreEqual(16, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.VolumeSerial)));
        Assert.AreEqual(24, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.ScanTimestampTicks)));
        Assert.AreEqual(48, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.UsnJournalIdentifier)));
        Assert.AreEqual(56, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.UsnNextUsn)));
        Assert.AreEqual(64, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.Generation)));
        Assert.AreEqual(88, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.ScanShape)));
    }

    [TestMethod]
    public void Header_DeclaresOneHundredSixtyFourBytesIncludingNamePostingAndLinkRegions()
    {
        Assert.AreEqual(164, Marshal.SizeOf<BlockHeader>());
        Assert.AreEqual(88, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.ScanShape)));
        Assert.AreEqual(96, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.AccessDeniedSubtreeCount)));
        Assert.AreEqual(100, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.NameEntryCount)));
        Assert.AreEqual(104, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.NameEntryCapacity)));
        Assert.AreEqual(108, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.BucketCount)));
        Assert.AreEqual(112, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.PostingBaseNameCount)));
        Assert.AreEqual(116, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.PostingBaseRowCount)));
        Assert.AreEqual(120, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.DeltaEntryCount)));
        Assert.AreEqual(124, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.DeltaCapacity)));
        Assert.AreEqual(128, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.RootRow)));
        Assert.AreEqual(132, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.LinkCapacity)));
        Assert.AreEqual(136, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.LinkRowCount)));
        Assert.AreEqual(140, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.FreeLinkRow)));
        Assert.AreEqual(144, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.LinkChangeNote)));
        Assert.AreEqual(152, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.OpenBootIdentity)));
        Assert.AreEqual(160, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.LinkChangeInProgress)));
    }

    [TestMethod]
    public void Header_FieldsFollowSpecOrder()
    {
        Assert.AreEqual(0, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.Magic)));
        Assert.AreEqual(4, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.FormatVersion)));
        Assert.AreEqual(8, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.ProducerKind)));
        Assert.AreEqual(12, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.Flags)));
        Assert.AreEqual(16, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.VolumeSerial)));
        Assert.AreEqual(24, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.ScanTimestampTicks)));
        Assert.AreEqual(32, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.RowCount)));
        Assert.AreEqual(36, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.SlotCapacity)));
        Assert.AreEqual(40, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.NamePoolUsed)));
        Assert.AreEqual(44, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.NamePoolCapacity)));
    }

    [TestMethod]
    public void Validate_GoodHeader_ReturnsNoRejection()
    {
        var header = ValidHeader();
        Assert.IsNull(BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    [DynamicData(nameof(BlockRejections.Rows), typeof(BlockRejections))]
    public void Validate_CorruptHeader_IsRejected(BlockRejectionKind kind)
    {
        var header = ValidHeader();
        BlockRejections.Corrupt(ref header, kind);
        Assert.AreEqual(BlockRejections.ExpectedResult(kind),
            BlockHeader.Validate(in header, BlockRejections.RequestedSerial(header.VolumeSerial, kind),
                ValidFileLength()));
    }

    [TestMethod]
    public void Validate_RowCountPastCapacity_IsInconsistent()
    {
        var header = ValidHeader();
        header.RowCount = header.SlotCapacity + 1;
        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    public void Validate_RootRowOutsidePublishedRows_IsInconsistent()
    {
        var header = ValidHeader();
        header.RootRow = header.RowCount;
        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    [DataRow(long.MinValue)]
    [DataRow(-1L)]
    [DataRow(long.MaxValue)]
    public void Validate_ScanTimestampOutsideDateTimeRange_IsInconsistent(long ticks)
    {
        var header = ValidHeader();
        header.ScanTimestampTicks = ticks;
        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    public void Validate_ScanTimestampAtTheDateTimeLimits_IsAccepted()
    {
        var header = ValidHeader();
        header.ScanTimestampTicks = DateTime.MinValue.Ticks;
        Assert.IsNull(BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
        header.ScanTimestampTicks = DateTime.MaxValue.Ticks;
        Assert.IsNull(BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    public void Validate_FileShorterThanRegions_IsInconsistent()
    {
        var header = ValidHeader();
        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.Validate(in header, 0xDEADBEEF, BlockLayout.PageSize));
    }

    [TestMethod]
    public void Validate_NamePoolUsedPastCapacity_IsAnInvalidNameDescriptor()
    {
        var header = ValidHeader();
        header.NamePoolUsed = header.NamePoolCapacity + 2;
        Assert.AreEqual(BlockValidationResult.InvalidNameDescriptor,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    public void Validate_MalformedStoredCacheTagFourCc_IsRejected()
    {
        // On-disk bytes are untrusted: a byte above 0x7f cannot have come from CacheTag's
        // public constructor, which enforces four ASCII characters, so it must not be
        // reported as a valid, trustworthy tag.
        var header = ValidHeader();
        header.CacheTagFourCc = 0x80000000;
        Assert.AreEqual(BlockValidationResult.WrongCacheTag,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    public void CompletionAndCapacityExhaustionProperties_ReadFlags()
    {
        var header = ValidHeader();
        Assert.IsTrue(header.IsComplete);
        Assert.IsFalse(header.IsCapacityExhausted);
        header.Flags |= BlockFlags.CapacityExhausted;
        Assert.IsTrue(header.IsCapacityExhausted);
    }

    [TestMethod]
    public void RootRow_SitsAtHeaderOffsetOneHundredTwentyEight()
    {
        Assert.AreEqual(128, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.RootRow)));
    }

    [TestMethod]
    public void VolumeSerial_FillsHeaderBytesSixteenToTwentyFour()
    {
        var header = new BlockHeader { VolumeSerial = 0x0807_0605_0403_0201 };

        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<BlockHeader>(in header));

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, bytes.Slice(16, 8).ToArray());
    }

    [TestMethod]
    public void Validate_SerialDifferingOnlyInTheUpperHalf_IsAWrongVolumeSerial()
    {
        var header = ValidHeader();
        header.VolumeSerial = 0x1111_2222_DEAD_BEEF;

        Assert.AreEqual(BlockValidationResult.WrongVolumeSerial,
            BlockHeader.Validate(in header, 0x3333_4444_DEAD_BEEF, ValidFileLength()));
        Assert.IsNull(BlockHeader.Validate(in header, 0x1111_2222_DEAD_BEEF, ValidFileLength()));
    }

    [TestMethod]
    public void LiveRowCount_SitsAtHeaderOffsetSeventyTwo()
    {
        Assert.AreEqual(72, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.LiveRowCount)));
    }

    [TestMethod]
    public void LiveFileCount_SitsAtHeaderOffsetSeventySixInsideTheAlignedLiveCountWord()
    {
        Assert.AreEqual(76, (int)Marshal.OffsetOf<BlockHeader>(nameof(BlockHeader.LiveFileCount)));

        var header = default(BlockHeader);
        BlockHeader.WriteLiveCounts(ref header, 0x0403_0201, 0x0807_0605);
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<BlockHeader>(in header));

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, bytes.Slice(72, 8).ToArray());
        Assert.AreEqual((0x0403_0201u, 0x0807_0605u), BlockHeader.ReadLiveCounts(in header));
    }

    [TestMethod]
    public void FormatVersion_IsSeventeen()
    {
        using var builder = new SyntheticBlockBuilder();
        builder.AddRoot();
        builder.Complete(DateTime.UnixEpoch);
        using var block = builder.OpenForReading(out var validation);
        Assert.IsNull(validation);
        Assert.IsNotNull(block);
        Assert.AreEqual(17u, block.Header.FormatVersion);
    }

    [TestMethod]
    public void Validate_BucketCountOffTheFormula_IsAnInvalidNameDescriptor()
    {
        var header = ValidHeader();
        header.BucketCount *= 2;
        Assert.AreEqual(BlockValidationResult.InvalidNameDescriptor,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    public void Validate_AnEntryCapacityOtherThanTheSlotCapacity_IsAccepted()
    {
        var header = ValidHeader();
        header.NameEntryCapacity = 2000;
        header.BucketCount = BlockLayout.ComputeBucketCount(2000);
        Assert.IsNull(BlockHeader.Validate(in header, 0xDEADBEEF, BlockLayout.TotalBlockBytes(100, 2000, BlockLayout.ComputeDeltaCapacity(100), 1000, 0)));
    }

    [TestMethod]
    public void Validate_FormatVersionEight_IsRejected()
    {
        var header = ValidHeader();
        header.FormatVersion = 8;
        Assert.AreEqual(BlockValidationResult.WrongFormatVersion,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
    }

    [TestMethod]
    [DataRow("BaseNamesPastPublishedNames")]
    [DataRow("BaseRowsPastRowCount")]
    [DataRow("DeltaCountPastCapacity")]
    [DataRow("ZeroDeltaCapacity")]
    [DataRow("DeltaCapacityAtIntegerLimit")]
    [DataRow("EntryCapacityBeyondPostingOffsets")]
    public void Validate_AnInconsistentPostingField_IsRejectedByBothValidators(string corruption)
    {
        var header = ValidHeader();
        switch (corruption)
        {
            case "BaseNamesPastPublishedNames": header.PostingBaseNameCount = header.NameEntryCount + 1; break;
            case "BaseRowsPastRowCount": header.PostingBaseRowCount = header.RowCount + 1; break;
            case "DeltaCountPastCapacity": header.DeltaEntryCount = header.DeltaCapacity + 1; break;
            case "ZeroDeltaCapacity": header.DeltaCapacity = 0; break;
            case "DeltaCapacityAtIntegerLimit": header.DeltaCapacity = int.MaxValue; break;
            default: header.NameEntryCapacity = int.MaxValue - 1; break;
        }

        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()), corruption);
        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.ValidateSection(in header, ValidFileLength()), corruption);
    }

    [TestMethod]
    public void Validate_ADeltaCapacityThatDisagreesWithTheFileLength_IsRejected()
    {
        var header = ValidHeader();
        header.DeltaCapacity *= 2;
        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
        Assert.AreEqual(BlockValidationResult.InconsistentRegions,
            BlockHeader.ValidateSection(in header, ValidFileLength()));
    }

    [TestMethod]
    public void Validate_ConsistentPostingCursors_AreAccepted()
    {
        var header = ValidHeader();
        header.PostingBaseNameCount = header.NameEntryCount;
        header.PostingBaseRowCount = header.RowCount;
        header.DeltaEntryCount = header.DeltaCapacity;
        Assert.IsNull(BlockHeader.Validate(in header, 0xDEADBEEF, ValidFileLength()));
        Assert.IsNull(BlockHeader.ValidateSection(in header, ValidFileLength()));
    }

    [TestMethod]
    public void BlockFileCreateOptions_SetsRootRowInHeader()
    {
        using var temporaryFile = new TempFile("mftlib-test", create: false);
        var path = temporaryFile.Path;
        using var block = TestBlocks.Create(path, ProducerKind.Mft, 256, 4096, volumeSerial: 0x12345678, rootRow: 5, deleteOnClose: true);
        Assert.AreEqual(5u, block.Header.RootRow);
    }

    [TestMethod]
    [DataRow("Magic", BlockValidationResult.WrongMagic)]
    [DataRow("FormatVersion", BlockValidationResult.WrongFormatVersion)]
    [DataRow("BucketCount", BlockValidationResult.InvalidNameDescriptor)]
    [DataRow("NamePoolBelowEntries", BlockValidationResult.InvalidNameDescriptor)]
    public void ValidateSection_ReportsTheFirstFailingCheckOfASectionHeader(string corruption,
        BlockValidationResult expected)
    {
        var header = ValidHeader();
        switch (corruption)
        {
            case "Magic": header.Magic ^= 1; break;
            case "FormatVersion": header.FormatVersion = BlockLayout.FormatVersion + 1; break;
            case "BucketCount": header.BucketCount += 1; break;
            default: header.NamePoolUsed = header.NameEntryCount - 1; break;
        }

        Assert.AreEqual(expected, BlockHeader.ValidateSection(in header, ValidFileLength()), corruption);
    }
}
