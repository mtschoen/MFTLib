using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

// The $MFT's attribute list names the records that hold the rest of its run list. A record there that is not the named
// extension, or does not hold the named extent, would map records to the wrong clusters, so the scan fails instead.
public partial class NativeMftProcessingTests
{
    const string NotAnExtensionOfTheMft = "MFT extension record is not in use as an extension of MFT record 0";
    const string AnotherSequenceNumber = "MFT extension record does not have the sequence number the attribute list names";
    const string NoListedExtent = "MFT extension record does not hold the data extent the attribute list names";
    const string ExtentsNotContiguous = "The MFT data extents are not contiguous";

    // Records 0 to 3 are cluster 1 and records 4 to 7 cluster 10. Record 2 is the extension that maps the second.
    const int SplitListAttribute = MftRunOffset + 0x38 + 0x48;
    const int SplitListEntry = SplitListAttribute + 0x18;
    const int SplitExtension = MftRunOffset + (2 * 1024);
    const int SplitExtent = SplitExtension + 0x38;

    static readonly Dictionary<string, (Action<byte[]> Damage, string Message)> DamagedExtensions = new()
    {
        ["freed record"] = (image => image[SplitExtension + 0x16] = 0, NotAnExtensionOfTheMft),
        ["ordinary base record"] = (image => SetReference(image, SplitExtension + 0x20, 0, 0), NotAnExtensionOfTheMft),
        ["extension of record 77"] = (image => SetReference(image, SplitExtension + 0x20, 77, 1), NotAnExtensionOfTheMft),
        ["extension of another incarnation of record 0"] =
            (image => SetReference(image, SplitExtension + 0x20, 0, 2), NotAnExtensionOfTheMft),
        ["reused record"] = (image => image[SplitExtension + 0x10] = 2, AnotherSequenceNumber),
        ["entry names another incarnation"] = (image => SetReference(image, SplitListEntry + 16, 2, 9), AnotherSequenceNumber),
        ["resident data"] = (image => WriteResidentData(image, SplitExtent), NoListedExtent),
        ["no data"] = (image => WriteEndMarker(image, SplitExtent), NoListedExtent),
        ["named stream"] = (image => image[SplitExtent + 9] = 1, NoListedExtent),
        ["extent starts past a gap"] = (image => WriteDataExtent(image, SplitExtent, 5, 10, 1), NoListedExtent),
        ["list and extent leave a gap"] = (image =>
        {
            WriteAttributeListEntry(image, SplitListEntry, 2, 5);
            WriteDataExtent(image, SplitExtent, 5, 10, 1);
        }, ExtentsNotContiguous),
        ["list and extent overlap the first extent"] = (image =>
        {
            WriteAttributeListEntry(image, SplitListEntry, 2, 0);
            WriteDataExtent(image, SplitExtent, 0, 10, 1);
        }, ExtentsNotContiguous),
        ["list names a negative position"] =
            (image => WriteAttributeListEntry(image, SplitListEntry, 2, -1), ExtentsNotContiguous)
    };

    static string[] DamagedExtensionNames() => [.. DamagedExtensions.Keys];

    [TestMethod]
    public void ParseMFTRecords_MftExtensionTheListNames_ReturnsTheRecordsItMaps()
    {
        Assert.AreSequenceEqual(["f1", "f3", "f4", "f5", "f6", "f7"], ReadNames(BuildSplitMftImage()));
    }

    [TestMethod]
    [DynamicData(nameof(DamagedExtensionNames))]
    public void ParseMFTRecords_MftExtensionTheListDoesNotDescribe_FailsTheParse(string damage)
    {
        var image = BuildSplitMftImage();
        DamagedExtensions[damage].Damage(image);

        AssertInvalidExtensionInput(image, DamagedExtensions[damage].Message);
    }

    [TestMethod]
    public void ParseMFTRecords_ExtensionHoldingExtentsAroundAnother_MapsThemInStreamOrder()
    {
        // Record 2 holds the extents at VCN 1 and 3 and record 3 the one between them.
        var records = Enumerable.Range(4, 12).ToDictionary(number => number, number => new DumpRecord($"f{number}", 5));
        var image = BuildSplitImage(MftDumpFixture.Build(1024, 16, records), 10, 14, 12);
        WriteEndMarker(image, SplitListAttribute +
            WriteResidentAttributeList(image, SplitListAttribute, (2, 1), (3, 2), (2, 3)));
        WriteFileRecord(image, SplitExtension, baseReference: MftReference);
        var second = SplitExtent + WriteDataExtent(image, SplitExtent, 1, 10, 1);
        WriteEndMarker(image, second + WriteDataExtent(image, second, 3, 12, 1));
        WriteMftExtensionRecord(image, SplitExtension + 1024, 1, 2, 14, 1);

        Assert.AreSequenceEqual(Enumerable.Range(4, 12).Select(number => $"f{number}").ToArray(), ReadNames(image));
    }

    static byte[] BuildSplitMftImage()
    {
        int[] files = [1, 3, 4, 5, 6, 7];
        var image = BuildSplitImage(MftDumpFixture.Build(1024, 8,
            files.ToDictionary(number => number, number => new DumpRecord($"f{number}", 5))), 10);
        WriteEndMarker(image, SplitListAttribute + WriteResidentAttributeList(image, SplitListAttribute, (2, 1)));
        WriteMftExtensionRecord(image, SplitExtension, 1, 1, 10, 1);
        return image;
    }

    // The first cluster of the MFT at cluster 1 and each later one at the cluster given. Record 0 maps only the first
    // and is left open for its attribute list.
    static byte[] BuildSplitImage(byte[] mft, params int[] laterClusters)
    {
        const int clusterSize = 4096;
        var image = BuildBootSector(32 * clusterSize);
        mft.AsSpan(0, clusterSize).CopyTo(image.AsSpan(MftRunOffset));
        for (var index = 0; index < laterClusters.Length; index++)
        {
            mft.AsSpan((index + 1) * clusterSize, clusterSize).CopyTo(image.AsSpan(laterClusters[index] * clusterSize));
        }

        WriteFileRecord(image, MftRunOffset);
        WriteNonResidentDataAttribute(image, MftRunOffset + 0x38, mft.Length, 1, 1);
        return image;
    }

    static string[] ReadNames(byte[] image)
    {
        using var volume = NativeTestHooks.OpenMemoryVolume(image);
        return ReadNames(volume.Handle);
    }

    static string[] ReadNames(SafeFileHandle volume)
    {
        using var result = new MftResult(MFTLibNative.Hooks._parseMftRecordsWithProgress(volume, false, 256,
            IntPtr.Zero, default));
        return result.ReadBatches(64).SelectMany(batch => batch).Select(record => record.FileName)
            .Where(name => name.StartsWith('f')).ToArray();
    }

    static void SetReference(byte[] image, int offset, uint segment, ushort sequence)
    {
        BitConverter.GetBytes(((ulong)sequence << 48) | segment).CopyTo(image, offset);
    }

    static void WriteResidentData(byte[] image, int offset)
    {
        Array.Clear(image, offset, 0x48);
        image[offset] = 0x80;
        image[offset + 4] = 0x20;
        image[offset + 0x10] = 8;
        image[offset + 0x14] = 0x18;
        WriteEndMarker(image, offset + 0x20);
    }
}
