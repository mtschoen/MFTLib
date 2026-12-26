using System.ComponentModel;
using System.Runtime.Versioning;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

// The $MFT holds records only up to its valid data length. The clusters allocated past it keep whatever was on disk,
// which after a quick format can be old records that look live.
public partial class NativeMftProcessingTests
{
    const int ValidDataLengthOffset = RecordZeroDataAttribute + 0x38;

    [TestMethod]
    [DataRow(4 * 1024, DisplayName = "a whole number of records")]
    [DataRow((4 * 1024) + 512, DisplayName = "half a record past the last one")]
    public void ParseMFTRecords_AllocatedRecordsPastTheValidData_AreNotReturned(long validDataLength)
    {
        var image = BuildEightFileImage(validDataLength);

        Assert.AreSequenceEqual(["f1.bin", "f2.bin", "f3.bin"], ReadNames(image));
        Assert.AreEqual(4UL, NativeTestHooks.ParseImage(image).TotalRecords);
    }

    [TestMethod]
    [DataRow((8 * 1024) + 1, DisplayName = "past the runs")]
    [DataRow(0, DisplayName = "no records")]
    [DataRow(1023, DisplayName = "less than record 0")]
    [DataRow(-1024, DisplayName = "negative")]
    public void ParseMFTRecords_ValidDataTheRunsCannotHold_FailsTheParse(long validDataLength)
    {
        AssertInvalidExtensionInput(BuildEightFileImage(validDataLength),
            "The MFT valid data length does not fit its data runs");
    }

    [TestMethod]
    public void ParseMFTRecords_ExtensionRecordPastTheValidData_FailsTheParse()
    {
        var data = BuildRecordZeroImage(out var next);
        WriteEndMarker(data, next + WriteResidentAttributeList(data, next, (AttributeListSegmentTwo, 256)));
        BitConverter.GetBytes(2 * 1024L).CopyTo(data, ValidDataLengthOffset);

        AssertInvalidExtensionInput(data, "MFT extension record lies past the MFT valid data");
    }

    // Record 0 on disk says four of the eight allocated records are valid; a mounted file system may know of more.
    [TestMethod]
    [DataRow(0, 4, DisplayName = "no mounted volume")]
    [DataRow(2, 4, DisplayName = "fewer than on disk")]
    [DataRow(6, 6, DisplayName = "more than on disk, within the runs")]
    [DataRow(8, 8, DisplayName = "all the runs hold")]
    public void ParseMFTRecords_MountedVolumeReportsItsValidData_ReturnsTheRecordsUpToTheLargerLength(int reported,
        int expected)
    {
        var (names, queries) = ReadMountedVolume(BuildEightFileImage(4 * 1024), _ => reported);

        Assert.AreSequenceEqual(Enumerable.Range(1, expected - 1).Select(number => $"f{number}.bin").ToArray(), names);
        Assert.AreEqual(1, queries);
    }

    // The $MFT has grown by an extent record 0 on disk does not list yet. Its records must not go missing silently.
    [TestMethod]
    public void ParseMFTRecords_MountedVolumeReportsMoreThanTheRunsHold_FailsTheParse()
    {
        var queries = 0;
        NativeTestHooks.MountedValidDataLengthSource source = () =>
        {
            queries++;
            return (8 * 1024) + 1;
        };
        NativeTestHooks.NativeSetMountedValidDataLengthSource(source);

        AssertInvalidExtensionInput(BuildEightFileImage(4 * 1024),
            "The MFT extents on disk do not yet cover its valid data. Retry the scan");
        Assert.AreEqual(3, queries);
        GC.KeepAlive(source);
    }

    [TestMethod]
    public void ParseMFTRecords_RecordZeroReachesDiskBetweenLayoutReads_ReturnsEveryRecord()
    {
        var current = BuildSplitMftImage();
        var image = (byte[])current.Clone();
        WriteEndMarker(image, SplitListAttribute); // record 0 before the second extent: no attribute list
        BitConverter.GetBytes(4 * 1024L).CopyTo(image, ValidDataLengthOffset);

        var (names, queries) = ReadMountedVolume(image, query =>
        {
            if (query == 2)
            {
                current.AsSpan(MftRunOffset, 1024).CopyTo(image.AsSpan(MftRunOffset));
            }

            return 8;
        });

        Assert.AreSequenceEqual(["f1", "f3", "f4", "f5", "f6", "f7"], names);
        Assert.AreEqual(2, queries);
    }

    // FSCTL_GET_NTFS_VOLUME_DATA answers a file's handle for the volume holding the file. An image of that very volume
    // carries its serial number too, but its own length still bounds it.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void ParseMFTRecords_ImageStoredOnTheVolumeItWasTakenFrom_KeepsItsOwnValidData()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var file = new TempFile();
        var image = BuildEightFileImage(4 * 1024);
        BitConverter.GetBytes(HostVolumeSerial(file.Path)).CopyTo(image, 0x48);
        using var volume = NativeTestHooks.OpenMemoryVolume(image, file.Path);

        Assert.AreSequenceEqual(["f1.bin", "f2.bin", "f3.bin"], ReadNames(volume.Handle));
    }

    [TestMethod]
    [DataRow(9, (byte)1, DisplayName = "a named stream")]
    [DataRow(0x10, (byte)5, DisplayName = "an extent starting at cluster 5 of the stream")]
    public void ParseMFTRecords_RecordZeroDataIsNotTheStartOfTheMft_FailsTheParse(int fieldOffset, byte value)
    {
        var image = BuildEightFileImage(8 * 1024);
        image[RecordZeroDataAttribute + fieldOffset] = value;

        AssertInvalidExtensionInput(image, "The first data attribute of MFT record 0 is not the start of the MFT");
    }

    // The file names a parse returns when the mounted file system reports reportedRecords(query) valid records on its
    // query-th answer, counted from one, and how often it was asked.
    static (string[] Names, int Queries) ReadMountedVolume(byte[] image, Func<int, int> reportedRecords)
    {
        var queries = 0;
        NativeTestHooks.MountedValidDataLengthSource source = () => (ulong)reportedRecords(++queries) * 1024;
        NativeTestHooks.NativeSetMountedValidDataLengthSource(source);
        var names = ReadNames(image);
        GC.KeepAlive(source);
        return (names, queries);
    }

    [SupportedOSPlatform("windows")]
    static ulong HostVolumeSerial(string path)
    {
        using var handle = File.OpenHandle(path);
        try
        {
            return NtfsVolumeInformation.Query(handle).VolumeSerialNumber;
        }
        catch (Win32Exception exception)
        {
            throw new AssertInconclusiveException($"The temporary directory is not on NTFS: {exception.Message}");
        }
    }

    // Two clusters hold records 0 to 7, a file in each after the first.
    internal static byte[] BuildEightFileImage(long validDataLength)
    {
        var records = Enumerable.Range(1, 7).ToDictionary(number => number,
            number => new DumpRecord($"f{number}.bin", 5) { Content = [(byte)number] });
        var image = Build(MftDumpFixture.Build(1024, 8, records));
        BitConverter.GetBytes(validDataLength).CopyTo(image, ValidDataLengthOffset);
        return image;
    }
}
