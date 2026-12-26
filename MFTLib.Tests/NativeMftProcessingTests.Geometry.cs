using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

public partial class NativeMftProcessingTests
{
    // --- Variable record size and geometry validation tests ---

    [TestMethod]
    public void ParseMFTRecords_VolumeRecordSizeOverride_InvalidSize_ReturnsError()
    {
        try
        {
            // Override with unsupported record size 1536
            NativeTestHooks.NativeSetVolumeRecordSizeOverride(1536);

            var data = BuildBootSector();
            WriteFileRecord(data, 4096);

            var result = NativeTestHooks.ParseImage(data);
            Assert.IsTrue(result.ErrorMessage.Contains("record size", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            NativeTestHooks.NativeResetTestState();
        }
    }

    [TestMethod]
    public void ParseMFTRecords_VolumeRecordSizeOverride_Supported1024_Succeeds()
    {
        try
        {
            NativeTestHooks.NativeSetVolumeRecordSizeOverride(1024);

            var data = BuildBootSector();
            WriteFileRecord(data, 4096, recordSize: 1024);
            const int dataAttribute = 4096 + 0x38;
            var dataLength = WriteNonResidentDataAttribute(
                data, dataAttribute, 1024L * 1024, 1, 256);
            WriteEndMarker(data, dataAttribute + dataLength);

            var result = NativeTestHooks.ParseImage(data);
            Assert.AreEqual(string.Empty, result.ErrorMessage);
            Assert.IsGreaterThan(0UL, result.TotalRecords);
        }
        finally
        {
            NativeTestHooks.NativeResetTestState();
        }
    }

    [TestMethod]
    public void ParseMFTRecords_VolumeRecordSizeOverride_Supported4096_Succeeds()
    {
        try
        {
            NativeTestHooks.NativeSetVolumeRecordSizeOverride(4096);

            var data = BuildBootSector();
            WriteFileRecord(data, 4096, 0x0001, 4096);
            const int dataAttribute = 4096 + 0x48;
            var dataLength = WriteNonResidentDataAttribute(
                data, dataAttribute, 1024L * 1024, 1, 256);
            WriteEndMarker(data, dataAttribute + dataLength);

            var result = NativeTestHooks.ParseImage(data);
            Assert.AreEqual(string.Empty, result.ErrorMessage);
            Assert.AreEqual(256UL, result.TotalRecords);
        }
        finally
        {
            NativeTestHooks.NativeResetTestState();
        }
    }

    [TestMethod]
    public void ResetTestState_ClearsVolumeRecordSizeOverride()
    {
        try
        {
            NativeTestHooks.NativeSetVolumeRecordSizeOverride(1536);
            NativeTestHooks.NativeResetTestState();

            var data = BuildBootSector();
            WriteFileRecord(data, 4096, recordSize: 1024);
            const int dataAttribute = 4096 + 0x38;
            var dataLength = WriteNonResidentDataAttribute(
                data, dataAttribute, 1024L * 1024, 1, 256);
            WriteEndMarker(data, dataAttribute + dataLength);

            var result = NativeTestHooks.ParseImage(data);
            Assert.IsFalse(result.ErrorMessage.Contains("record size", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            NativeTestHooks.NativeResetTestState();
        }
    }

    // Off Windows a file descriptor's boot sector sizes the records: a real file, the subject being the pread of it.
    [TestMethod]
    [TestCategory("DumpFile")]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow((byte)0xF6, "", DisplayName = "-10 declares 1024-byte records")]
    [DataRow((byte)0x00, RecordSizeRefusal, DisplayName = "zero declares no record size")]
    public void ParseMFTRecords_OffWindowsWithoutAnOverride_TakesTheRecordSizeFromTheBootSector(
        byte clustersPerFileRecord, string expectedError)
    {
        AssertBootSectorRecordSize(NativeTestHooks.ParseImageFile(BuildBootSectorSizedImage(clustersPerFileRecord)),
            expectedError);
    }

    // An in-memory volume has no file system to ask on any platform, so its boot sector sizes the records.
    [TestMethod]
    [DataRow((byte)0xF6, "", DisplayName = "-10 declares 1024-byte records")]
    [DataRow((byte)0x01, "MFT record 0 has an invalid fixup", DisplayName = "one cluster declares 4096-byte records")]
    [DataRow((byte)0x00, RecordSizeRefusal, DisplayName = "zero declares no record size")]
    [DataRow((byte)0xE0, RecordSizeRefusal, DisplayName = "-32 declares a size past the supported range")]
    public void ParseMFTRecords_MemoryVolumeWithoutAnOverride_TakesTheRecordSizeFromTheBootSector(
        byte clustersPerFileRecord, string expectedError)
    {
        AssertBootSectorRecordSize(NativeTestHooks.ParseImage(BuildBootSectorSizedImage(clustersPerFileRecord)),
            expectedError);
    }

    const string RecordSizeRefusal = "Failed to query volume record size or unsupported record size";

    // 1024-byte records in a 1 MiB $MFT at cluster 1, under a boot sector declaring clustersPerFileRecord.
    static byte[] BuildBootSectorSizedImage(byte clustersPerFileRecord)
    {
        var data = BuildBootSector();
        data[0x40] = clustersPerFileRecord;
        WriteFileRecord(data, 4096, recordSize: 1024);
        const int dataAttribute = 4096 + 0x38;
        var dataLength = WriteNonResidentDataAttribute(data, dataAttribute, 1024L * 1024, 1, 256);
        WriteEndMarker(data, dataAttribute + dataLength);
        return data;
    }

    static void AssertBootSectorRecordSize(MftParseResult result, string expectedError)
    {
        Assert.AreEqual(expectedError, result.ErrorMessage);
        if (expectedError.Length == 0)
        {
            Assert.AreEqual(1024UL, result.TotalRecords);
        }
    }

    // Above 128 sectors the boot sector's sectors-per-cluster byte is the negative base-2 logarithm of the count.
    [TestMethod]
    [DataRow((byte)0x80, 64 * 1024, DisplayName = "128 sectors, the largest plain count")]
    [DataRow((byte)0xF8, 128 * 1024, DisplayName = "-8 declares 256 sectors")]
    [DataRow((byte)0xF4, 2 * 1024 * 1024, DisplayName = "-12 declares 4096 sectors, the largest cluster")]
    public void ParseMFTRecords_LargeClusters_FindsTheMftAtItsCluster(byte sectorsPerCluster, int clusterSize)
    {
        var result = NativeTestHooks.ParseImage(BuildClusterSizedImage(sectorsPerCluster, clusterSize));

        Assert.AreEqual(string.Empty, result.ErrorMessage);
        Assert.AreEqual((ulong)(clusterSize / 1024), result.TotalRecords);
    }

    [TestMethod]
    [DataRow((byte)0x00, DisplayName = "no sectors")]
    [DataRow((byte)0x03, DisplayName = "not a power of two")]
    [DataRow((byte)0x81, DisplayName = "above the largest plain count")]
    [DataRow((byte)0xF3, DisplayName = "-13 declares a cluster past 4096 sectors")]
    public void ParseMFTRecords_ClusterSizeNtfsDoesNotDefine_FailsTheParse(byte sectorsPerCluster)
    {
        var result = NativeTestHooks.ParseImage(BuildClusterSizedImage(sectorsPerCluster, 4096));

        Assert.AreEqual("The boot sector declares an unsupported cluster size", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
    }

    // A one-cluster $MFT at cluster 1, under a boot sector declaring sectorsPerCluster.
    static byte[] BuildClusterSizedImage(byte sectorsPerCluster, int clusterSize)
    {
        var data = BuildBootSector(2 * clusterSize);
        data[0x0D] = sectorsPerCluster;
        WriteFileRecord(data, clusterSize);
        var dataAttribute = clusterSize + 0x38;
        var dataLength = WriteNonResidentDataAttribute(data, dataAttribute, clusterSize, 1, 1);
        WriteEndMarker(data, dataAttribute + dataLength);
        return data;
    }
}
