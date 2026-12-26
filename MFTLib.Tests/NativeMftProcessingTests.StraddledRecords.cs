using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.SyntheticNtfsImage;

namespace MFTLib.Tests;

public partial class NativeMftProcessingTests
{
    internal const int StraddledRecordSize = 8192;

    internal static string WriteStraddledImage(string path, (int Clusters, int HoleBefore)[] runs)
    {
        var records = new Dictionary<int, DumpRecord> { [0] = new DumpRecord("$MFT", 5) };
        for (var number = 1; number <= 5; number++)
        {
            records[number] = new DumpRecord($"f{number}.bin", 5);
        }

        FragmentedNtfsImage.WriteRuns(path, MftDumpFixture.Build(StraddledRecordSize, 6, records), runs,
            StraddledRecordSize);
        return path;
    }

    static (ulong Number, string Name)[] ScanStraddledImage(string path, uint bufferSizeRecords,
        List<(ulong Scanned, ulong Total)>? progress = null)
    {
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(StraddledRecordSize);
        using var image = File.OpenHandle(path);
        using var registration = new NativeProgressRegistration(new SynchronousProgress<MftScanProgress>(
            sample => progress?.Add(((ulong)sample.RecordsScanned, (ulong)sample.TotalRecords))));
        using var result = new MftResult(MFTLibNative.Hooks._parseMftRecordsWithProgress(image, false,
            bufferSizeRecords, IntPtr.Zero, progress is null ? default : registration.Callback));
        return result.ReadBatches(64).SelectMany(batch => batch)
            .Where(record => record.FileName.StartsWith('f'))
            .Select(record => (record.RecordNumber, record.FileName)).ToArray();
    }

    static void AssertFiveFiles((ulong Number, string Name)[] actual)
    {
        Assert.AreSequenceEqual(
            Enumerable.Range(1, 5).Select(number => ((ulong)number, $"f{number}.bin")).ToArray(), actual);
    }

    [TestMethod]
    [DataRow(3, 9, DisplayName = "a run ends inside record 1")]
    [DataRow(4, 8, DisplayName = "runs end at record boundaries")]
    public void ParseMFTRecords_RecordAcrossRuns_ReadsFollowingRecordsAtTheirLogicalNumbers(int firstRunClusters,
        int secondRunClusters)
    {
        using var file = new TempFile(create: false);
        WriteStraddledImage(file.Path, [(firstRunClusters, 0), (secondRunClusters, 1)]);
        var progress = new List<(ulong Scanned, ulong Total)>();

        var actual = ScanStraddledImage(file.Path, 2, progress);

        AssertFiveFiles(actual);
        Assert.AreEqual(6UL, progress[^1].Scanned);
        Assert.AreEqual(6UL, progress[^1].Total);
        Assert.AreEqual(1, progress.Count(sample => sample.Scanned == 6));
    }

    [TestMethod]
    [DataRow(1U, DisplayName = "one-record chunks")]
    [DataRow(2U, DisplayName = "two-record chunks")]
    public void ParseMFTRecords_EveryRecordAcrossOneClusterRuns_ReadsAcrossChunkEdges(uint bufferSizeRecords)
    {
        using var file = new TempFile(create: false);
        WriteStraddledImage(file.Path, [.. Enumerable.Range(0, 12).Select(run => (1, run == 0 ? 0 : 1))]);

        AssertFiveFiles(ScanStraddledImage(file.Path, bufferSizeRecords));
    }

    [TestMethod]
    public void ParseMFTRecords_SecondPieceOfStraddledRecordFails_ReportsIncompleteRead()
    {
        using var file = new TempFile(create: false);
        var records = new Dictionary<int, DumpRecord>
        {
            [0] = new DumpRecord("$MFT", 5),
            [1] = new DumpRecord("f1.bin", 5)
        };
        FragmentedNtfsImage.WriteRuns(file.Path, MftDumpFixture.Build(StraddledRecordSize, 2, records), [(3, 0), (1, 1)],
            StraddledRecordSize);
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(StraddledRecordSize);
        // Boot sector, record 0, record 0's chunk, the straddled record's first piece, then its second piece.
        NativeTestHooks.NativeSetReadFailCountdown(5);

        var result = NativeTestHooks.ParseImageFile(File.ReadAllBytes(file.Path), 1);

        Assert.AreEqual("The volume could not be read completely.", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
    }

    [TestMethod]
    public void ParseMFTRecords_MftExtensionAcrossRuns_ReadsItsDataRuns()
    {
        using var file = new TempFile(create: false);
        WriteStraddledImage(file.Path, [(3, 0), (9, 1)]);
        var image = File.ReadAllBytes(file.Path);
        const int recordZero = FragmentedNtfsImage.ClusterSize;
        var dataAttribute = recordZero + MftDumpFixture.FirstAttributeOffset(image.AsSpan(recordZero));
        var dataLength = BitConverter.ToInt32(image, dataAttribute + 4);
        var listAttribute = dataAttribute + dataLength;
        var listLength = WriteResidentAttributeList(image, listAttribute, (1, 12));
        WriteEndMarker(image, listAttribute + listLength);

        const int extension = 3 * FragmentedNtfsImage.ClusterSize;
        BitConverter.GetBytes(MftReference).CopyTo(image, extension + 0x20);
        var extensionAttribute = extension + MftDumpFixture.FirstAttributeOffset(image.AsSpan(extension));
        var extensionDataLength = WriteDataExtent(image, extensionAttribute, 12, 4, 1);
        WriteEndMarker(image, extensionAttribute + extensionDataLength);
        File.WriteAllBytes(file.Path, image);

        Assert.AreSequenceEqual(
            Enumerable.Range(2, 4).Select(number => ((ulong)number, $"f{number}.bin")).ToArray(),
            ScanStraddledImage(file.Path, 2));
    }
}
