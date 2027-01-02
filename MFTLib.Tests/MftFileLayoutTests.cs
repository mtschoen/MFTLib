using System.Buffers.Binary;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
[DoNotParallelize]
[OSCondition(OperatingSystems.Windows)]
[TestCategory("OsSpecific")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class MftFileLayoutTests
{
    const ulong Reference = (1UL << 48) | 9;

    [TestCleanup]
    public void Cleanup()
    {
        NativeTestHooks.NativeResetTestState();
        FileUtilities.Hooks.ResetToDefaults();
    }

    static FileLayoutResult Query()
    {
        using var volume = FakeVolumeHandle.OpenVolume('T', out _);
        using var stream = volume.OpenSliceStream(null, null, new MftScanOptions(), CancellationToken.None);
        return stream.QueryLinks(Reference, CancellationToken.None);
    }

    [TestMethod]
    [DataRow(122u)]
    [DataRow(234u)]
    public void Layout_ReturnsEveryLongNameAndTheSameAnswersUsn(uint shortBufferError)
    {
        using var volume = new MountedMftFake(HardLinkVolume.Build(HardLinkVolume.Records()))
        {
            LinkBufferBytesNeeded = 200_000,
            ShortBufferError = shortBufferError,
            LastUsn = 1234567890123
        };
        var answer = Query().Answer!.Value;
        Assert.AreEqual(volume.LastUsn, answer.LastUsn);
        Assert.AreSequenceEqual([new FileLinkName(6, "a.txt"), new(6, "b.txt"), new(7, "a.txt"), new(5, "café.txt")],
            answer.Names.ToArray(), SequenceOrder.InAnyOrder);
        Assert.AreSequenceEqual([65536u, 131072u, 262144u], volume.LinkQueries.Select(q => q.BufferBytes).ToArray());
    }

    [TestMethod]
    [DataRow(38u)]
    [DataRow(2u)]
    public void Layout_FileDisappeared_ReturnsNoAnswer(uint error)
    {
        using var volume = new MountedMftFake([]) { LinkQueryError = error };
        var result = Query();
        Assert.IsNull(result.Answer);
        Assert.AreEqual(error == 2 ? FileLayoutMiss.FileNotFound : FileLayoutMiss.EndOfFile, result.Miss);
    }

    [TestMethod]
    [DataRow(5u)]
    [DataRow(122u)]
    [DataRow(234u)]
    public void Layout_FailedOrTooLarge_RefusesTheRead(uint error)
    {
        using var volume = new MountedMftFake([]) { LinkQueryError = error };
        var failure = Assert.ThrowsExactly<IOException>(() => Query());
        Assert.Contains($"{Reference:X16}", failure.Message);
        Assert.AreEqual(error == 5 ? 65536u : 1048576u, volume.LinkQueries[^1].BufferBytes);
    }

    [TestMethod]
    public void Layout_OrdinaryFileHandle_ReportsTheWindowsControlError()
    {
        using var file = new TempFile();
        using var handle = File.OpenHandle(file.Path);

        var failure = Assert.ThrowsExactly<IOException>(() => new MftFileLayout(handle)
            .Query(Reference, CancellationToken.None));

        Assert.Contains($"FSCTL_QUERY_FILE_LAYOUT for 0x{Reference:X16}: Windows error", failure.Message);
    }

    [TestMethod]
    [DataRow("no entries", FileLayoutMiss.NoEntry)]
    [DataRow("reused", FileLayoutMiss.ReusedRecord)]
    [DataRow("no names", FileLayoutMiss.NoNames)]
    [DataRow("DOS only", FileLayoutMiss.DosOnly)]
    public void Layout_NoUsableIncarnation_RequiresJournalDeleteProof(string scenario, object expected)
    {
        var records = HardLinkVolume.Records();
        records[9] = scenario switch
        {
            "reused" => records[9] with { SequenceNumber = 5 },
            "no names" => new DumpRecord("empty", 5) { OmitFileName = true },
            "DOS only" => new DumpRecord("ALIAS~1", 5) { FileNameNamespace = 2 },
            _ => records[9]
        };
        using var volume = new MountedMftFake(HardLinkVolume.Build(records))
        {
            LayoutAnswer = scenario == "no entries" ? new byte[16] : null
        };
        var result = Query();
        Assert.IsNull(result.Answer);
        Assert.AreEqual((FileLayoutMiss)expected, result.Miss);
        if (scenario == "reused")
        {
            Assert.AreEqual((5UL << 48) | 9, result.ReturnedReference);
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Layout_ReusedRecord_OnlyTheRequestedIncarnationsDeleteProvesLoss(bool matchingDelete)
    {
        var records = HardLinkVolume.Records();
        records[9] = records[9] with { SequenceNumber = 5 };
        using var mounted = new MountedMftFake(HardLinkVolume.Build(records));
        var queries = mounted.LinkQueries;
        using var volume = FakeVolumeHandle.OpenVolume('T', out _);
        using var stream = volume.OpenSliceStream(null, null, new MftScanOptions(), CancellationToken.None);
        using var block = TestBlocks.Create(producer: ProducerKind.Mft, rootRow: 5);
        var writer = new BlockWriter(block);
        var data = new RowColumns(5, RowFlags.InUse, 32, 101, DateTime.UnixEpoch.Ticks, 1);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(5, ".", data with { Flags = RowFlags.InUse | RowFlags.Directory }));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(9, "old", data));
        var armed = new UsnJournalCursor(7, 100);
        var journal = new ScriptedVolumeAccess
        {
            CursorQuery = _ => armed with { NextUsn = queries.Count == 0 ? 200 : 300 },
            JournalRead = (_, since, _) => since == armed
                ? ([JournalEntries.Create(9, 101, "removed", UsnReason.HardLinkChange, sequenceNumber: 1)],
                    armed with { NextUsn = 200 })
                : ([JournalEntries.Create(9, 201, "old", UsnReason.FileDelete, sequenceNumber: matchingDelete ? (ushort)1 : (ushort)5)],
                    armed with { NextUsn = 300 })
        };
        var window = new ScanWindow('T', armed, journal, stream, new RecordingOperationReporter(), CancellationToken.None);
        using var links = new MftLinkRowWriter(writer, null, window, null, CancellationToken.None);
        links.Preflight();
        if (matchingDelete)
        {
            Assert.AreEqual(0L, window.Restore(writer, links));
            links.Finalize(MftBlockLinkSink.Instance);
            Assert.IsTrue(writer.TryFindFileRow(9, 5, "removed", out var link));
            Assert.AreEqual((ushort)1, block.FileSequenceAt(link));
        }
        else
        {
            var error = Assert.ThrowsExactly<InvalidDataException>(() => window.Restore(writer, links));
            Assert.Contains("0x0001000000000009", error.Message);
            Assert.Contains("0x0005000000000009", error.Message);
            Assert.Contains("no matching journal delete", error.Message);
            Assert.AreEqual(0u, block.LinkRowCount);
        }
        Assert.HasCount(1, queries);
    }

    [TestMethod]
    [DataRow(1024)]
    [DataRow(1025)]
    public void Layout_ExtraInfoBeforeNames_EnforcesTheNtfsLimit(int count)
    {
        const int firstName = 120;
        var bytes = new byte[firstName + (count * 32)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 16);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), Reference);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), firstName - 16);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(48), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(52), 64);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(104), 1200);
        for (var index = 0; index < count; index++)
        {
            var entry = bytes.AsSpan(firstName + (index * 32));
            BinaryPrimitives.WriteInt32LittleEndian(entry, index + 1 == count ? 0 : 32);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], 3);
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..], 5);
            BinaryPrimitives.WriteInt32LittleEndian(entry[16..], 8);
            System.Text.Encoding.Unicode.GetBytes($"{index:D4}", entry[24..]);
        }
        using var volume = new MountedMftFake(HardLinkVolume.Build(HardLinkVolume.Records())) { LayoutAnswer = bytes };
        if (count == 1024)
        {
            Assert.HasCount(count, Query().Answer!.Value.Names);
            return;
        }
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => Query());
        Assert.Contains("1024", failure.Message);
    }

    [TestMethod]
    public void Layout_DirectoryWithPrimaryAndDosFlags_ReturnsItsLongName()
    {
        var records = HardLinkVolume.Records();
        records[9] = new DumpRecord("folder", 5) { IsDirectory = true, FileNameNamespace = 3 };
        using var volume = new MountedMftFake(HardLinkVolume.Build(records));
        Assert.AreEqual(new FileLinkName(5, "folder"), Query().Answer!.Value.Names.Single());
    }

    [TestMethod]
    [DataRow(0, 0, 2)]
    [DataRow(0, 65537, 1)]
    [DataRow(20, 0, 40)]
    [DataRow(40, 0, 1)]
    [DataRow(48, 0, 40)]
    [DataRow(52, 0, 55)]
    [DataRow(52, 0, int.MaxValue)]
    [DataRow(4, 8, 0)]
    [DataRow(4, 0, int.MaxValue)]
    [DataRow(32, 0, 100)]
    [DataRow(48, 0, 0)]
    [DataRow(48, 0, int.MaxValue)]
    [DataRow(56, 0, 12)]
    [DataRow(56, 0, int.MaxValue)]
    [DataRow(72, 0, 0)]
    [DataRow(72, 0, 13)]
    [DataRow(72, 0, 512)]
    [DataRow(72, 0, 510)]
    [DataRow(72, 76, 10)]
    [DataRow(38, 0, -1)]
    public void Layout_MalformedAnswer_IdentifiesReferenceAndRule(int offset, int truncate, int value)
    {
        using var volume = new MountedMftFake(HardLinkVolume.Build(HardLinkVolume.Records()))
        {
            CorruptLinkAnswer = bytes =>
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
                return truncate == 0 ? bytes.Length : truncate;
            }
        };
        var failure = Assert.ThrowsExactly<InvalidDataException>(() => Query());
        Assert.Contains($"{Reference:X16}", failure.Message);
        Assert.IsTrue(failure.Message.Length <= 256);
        if (offset == 32)
        {
            Assert.Contains($"{(1UL << 48) | 100:X16}", failure.Message);
        }
    }

    [TestMethod]
    public void Layout_NegativeUsn_IdentifiesTheRule()
    {
        using var volume = new MountedMftFake(HardLinkVolume.Build(HardLinkVolume.Records())) { LastUsn = -1 };
        Assert.Contains("USN", Assert.ThrowsExactly<InvalidDataException>(() => Query()).Message);
    }
}
