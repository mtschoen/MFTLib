using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;

namespace MFTLib.Tests;

public sealed partial class EveryNameScanTests
{
    const int ManyNameFiles = 3600;

    // Five extension names for each of ManyNameFiles files: more than one delivery of links holds.
    static Dictionary<int, DumpRecord> ManyExtensionNames()
    {
        var records = new Dictionary<int, DumpRecord>
        {
            [0] = new DumpRecord("$MFT", 5),
            [5] = new DumpRecord(".", 5) { IsDirectory = true }
        };
        for (var file = 0; file < ManyNameFiles; file++)
        {
            var number = 8 + (file * 2);
            var name = $"f{file}";
            records[number] = new DumpRecord(name, 5) { AttributeList = true };
            records[number + 1] = HardLinkVolume.Extension(number, 1,
                [.. Enumerable.Range(0, 5).Select(link => (name + "-" + link, 5UL))]);
        }

        return records;
    }

    sealed record Scanned(BlockFile Block, BlockWriteResult Result) : IDisposable
    {
        public void Dispose() => Block.Dispose();
    }

    // Writes the records as a volume image and scans it through the native volume parse.
    Scanned ScanVolume(byte[] records, uint chunkRecords, IMftLinkRowSink sink, bool includeFreed = false,
        uint namePoolCapacity = 1 << 20, CancellationToken? cancellation = null)
    {
        var options = new MftScanOptions { IncludeFreed = includeFreed };
        var cancellationToken = cancellation ?? TestContext.CancellationToken;
        var path = Path.Combine(_directory.Path, "volume.img");
        SyntheticNtfsImage.Write(path, records);
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(1024);
        FileUtilities.Hooks._getVolumeHandle = _ => File.OpenHandle(path);
        using var volume = MftVolume.Open(new VolumeKey('C'), chunkRecords);
        using var source = volume.OpenSliceStream(null, null, options, cancellationToken);
        return Write(source, records.Length / 1024, options, namePoolCapacity, sink, cancellationToken);
    }

    Scanned ScanDump(byte[] records, IMftLinkRowSink sink)
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, records);
        using var input = MftDumpInput.Open(path);
        using var source = input.OpenSliceStream(null, null, TestContext.CancellationToken);
        return Write(source, records.Length / 1024, new MftScanOptions(), 1 << 20, sink, TestContext.CancellationToken);
    }

    static Scanned Write(IMftSliceSource source, int slots, MftScanOptions options, uint namePoolCapacity,
        IMftLinkRowSink sink, CancellationToken cancellationToken)
    {
        // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the returned Scanned, which disposes it
        var block = TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: (uint)slots,
            namePoolCapacity: namePoolCapacity, volumeSerial: 0, rootRow: 5);
        try
        {
            var result = MftBlockRowWriter.Write(new BlockWriter(block), source, options, null, cancellationToken, sink);
            return new Scanned(block, result);
        }
        catch
        {
            block.Dispose();
            throw;
        }
    }

    // The names the live rows carry.
    static IEnumerable<FileName> Rows(BlockFile block)
    {
        for (var index = 0; index < block.RowCount; index++)
        {
            var row = block.Rows[index];
            if (row.IsLive)
            {
                yield return new FileName((ulong)index, block.SequenceNumbers[index], row.ParentRow,
                    NamePool.ReadRowName(block, (uint)index).ToString());
            }
        }
    }
}
