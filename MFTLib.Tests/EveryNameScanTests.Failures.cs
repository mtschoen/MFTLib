using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public sealed partial class EveryNameScanTests
{
    [TestMethod]
    public void Volume_CancelledWhileLinksArrive_StopsWithoutHandingOverMore()
    {
        using var cancellation = new CancellationTokenSource();
        var sink = new RecordingLinkSink { Added = cancellation.Cancel };

        Assert.ThrowsExactly<OperationCanceledException>(() => ScanVolume(
            HardLinkVolume.Build(HardLinkVolume.Records()), 4, sink,
            cancellation: cancellation.Token));

        Assert.IsNotEmpty(sink.Links);
    }

    // The native parse sees cancellation between chunks, with names already pooled, and reports it.
    [TestMethod]
    public void Volume_CancelledBetweenChunks_ReportsCancellation()
    {
        var sink = new RecordingLinkSink();
        NativeTestHooks.NativeSetMaxThreads(1);
        NativeTestHooks.NativeSetCancelCheckCountdown(12);

        Assert.ThrowsExactly<OperationCanceledException>(() => ScanVolume(
            HardLinkVolume.Build(HardLinkVolume.Records()), 4, sink));
    }

    // The sink stops the parse at its first batch of extension names, which is not the last.
    [TestMethod]
    [TestCategory("DumpFile")]
    public unsafe void Dump_SinkStopsAmongTheExtensionLinks_GetsNoMoreAndReportsCancelled()
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, HardLinkVolume.Build(ManyExtensionNames(), 8192));
        using var input = MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(path), out _);
        var linkCalls = 0;
        delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, ushort*, ulong, int> slice = &KeepParsing;
        delegate* unmanaged[Cdecl]<IntPtr, MftExtensionDataSize*, ulong, int> extensions = &KeepSizes;
        delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, uint, ushort*, ulong, int> links = &StopAtLinks;
        var sink = new MftParseSink
        {
            Slice = (IntPtr)slice,
            Extensions = (IntPtr)extensions,
            Links = (IntPtr)links,
            Context = (IntPtr)(&linkCalls)
        };
        var sinkAddress = (IntPtr)(&sink);

        Assert.ThrowsExactly<OperationCanceledException>(() => new MftResult(
            MFTLibNative.ParseMftDumpInputStreaming(input, 8192, IntPtr.Zero, default, sinkAddress),
            TestContext.CancellationToken));

        Assert.AreEqual(1, linkCalls);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe int KeepParsing(IntPtr context, byte* entries, ulong entryCount, ushort* strings, ulong units) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe int KeepSizes(IntPtr context, MftExtensionDataSize* sizes, ulong count) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe int StopAtLinks(IntPtr context, byte* links, ulong count, uint stride, ushort* strings, ulong units)
    {
        (*(int*)context)++;
        return 1;
    }

    [TestMethod]
    public void Volume_AllocationFails_ReportsOutOfMemory()
    {
        NativeTestHooks.NativeSetAllocFailCountdown(-1);

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => ScanVolume(
            HardLinkVolume.Build(HardLinkVolume.Records()), 64,
            new RecordingLinkSink()));

        Assert.AreEqual("Out of memory in native operation", failure.Message);
    }

    [TestMethod]
    [DataRow(1024u, DisplayName = "the name regions have room, so every name is counted")]
    [DataRow(64u, DisplayName = "the name pool is full, so the scan stops for a larger block")]
    public void Volume_SinkRefusesALink_CountsItAsSkipped(uint namePoolCapacity)
    {
        var sink = new RecordingLinkSink { Refusal = WriteRefusal.NamePool };

        using var scanned = ScanVolume(HardLinkVolume.Build(HardLinkVolume.Records()), 64,
            sink, namePoolCapacity: namePoolCapacity);

        Assert.AreEqual(sink.Links.Count, scanned.Result.SkippedRecordCount);
        Assert.IsNotEmpty(sink.Links);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void Dump_LinkUnderAParentPastTheIndex_IsRejected()
    {
        var records = new Dictionary<int, DumpRecord>
        {
            [0] = new DumpRecord("$MFT", 5),
            [5] = new DumpRecord(".", 5) { IsDirectory = true },
            [8] = new DumpRecord("near", 5) { FurtherNames = [("far", 100_000)] }
        };

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => ScanDump(HardLinkVolume.Build(records),
            new RecordingLinkSink()));

        Assert.Contains("outside the index range", failure.Message);
    }

    [TestMethod]
    public void Write_ProductionSinkExtendsFromZeroAndWritesTheAcceptedLink()
    {
        using var block = CreateBlock();
        using var source = new LinkSource(Link(8, 1, 5, "alias"));

        var result = MftBlockRowWriter.Write(new BlockWriter(block), source,
            new MftScanOptions(), null, TestContext.CancellationToken, MftBlockLinkSink.Instance);

        Assert.AreEqual(0L, result.SkippedRecordCount);
        Assert.AreEqual(LinkLayout.PlanScanCapacity(1, block.SlotCapacity), block.LinkCapacity);
        Assert.AreEqual(1u, block.LinkRowCount);
        Assert.AreEqual("alias", NamePool.ReadRowName(block, LinkLayout.FirstRowIndex).ToString());
        Assert.AreEqual(BlockLayout.TotalBlockBytes(block.SlotCapacity, block.NameEntryCapacity,
            block.DeltaCapacity, block.NamePoolCapacity, block.LinkCapacity), block.Length);
    }

    [TestMethod]
    public void Write_LinkUnderAWideParentOrWithoutAName_IsSkippedAndCounted()
    {
        using var block = CreateBlock();
        var sink = new RecordingLinkSink();
        using var source = new LinkSource(Link(8, 1, 0x1_0000_0000, "wide"), Link(8, 1, 5, ""), Link(8, 1, 5, "kept"),
            Link(8, 1, 8, "under file"), Link(40, 1, 5, "past every row"), Link(8, 2, 5, "stale"),
            Link(7, 1, 5, "deleted alias"), Link(6, 0, 5, "unallocated alias"));

        var result = MftBlockRowWriter.Write(new BlockWriter(block), source,
            new MftScanOptions { IncludeFreed = true }, null, TestContext.CancellationToken, sink);

        Assert.AreEqual(3L, result.SkippedRecordCount);
        Assert.IsTrue(block.RowAt(7).IsDeleted);
        Assert.AreSequenceEqual([new FileName(8, 1, 5, "kept")], sink.Links.ToArray());
    }

    [TestMethod]
    public void Write_LinkNamePastItsPool_IsRejected()
    {
        using var block = CreateBlock();
        var link = Link(8, 1, 5, "name");
        BinaryPrimitives.WriteUInt64LittleEndian(link.Links.AsSpan(16), 100);
        using var source = new LinkSource(link);

        Assert.ThrowsExactly<InvalidDataException>(() => MftBlockRowWriter.Write(new BlockWriter(block), source,
            new MftScanOptions(), null, TestContext.CancellationToken));
    }

    [TestMethod]
    public void Write_SinkRefusesThePlannedLinkCapacity_ReportsAnInvariantFailure()
    {
        using var block = CreateBlock();
        using var source = new LinkSource(Link(8, 1, 5, "alias"));
        var sink = new RecordingLinkSink { Refusal = WriteRefusal.Links };

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            MftBlockRowWriter.Write(new BlockWriter(block), source, new MftScanOptions(), null,
                TestContext.CancellationToken, sink));

        Assert.Contains("link capacity did not fit", failure.Message);
        Assert.AreEqual(0u, block.LinkRowCount);
    }

    static BlockFile CreateBlock() => TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: 32,
        namePoolCapacity: 1024, volumeSerial: 0, rootRow: 5);

    static unsafe MftParsedSlice Link(ulong record, ushort sequence, ulong parent, string name)
    {
        var bytes = new byte[MFTLibNative.NativeCompactLinkSize];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, record);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), parent);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(24), (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26), sequence);
        fixed (byte* link = bytes)
        fixed (char* units = name)
        {
            return MftParsedSlice.CopyLinksFromNative(link, 1, MFTLibNative.NativeCompactLinkSize, (ushort*)units,
                (ulong)name.Length);
        }
    }

    // Base rows followed by link slices and no extension data sizes slice.
    sealed class LinkSource(params MftParsedSlice[] links) : IMftSliceSource
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices() =>
        [
            MftParsedSlice.Pack([new MftRecord(5, 5, new MftRecordFields(3, 0, 0, 0, 1, 5), "."),
                new MftRecord(7, 5, new MftRecordFields(0, 0, 0, 0, 1, 5), "deleted"),
                new MftRecord(8, 5, new MftRecordFields(1, 0, 0, 0, 1, 5), "file")]),
            .. links
        ];

        public MftSliceCompletion Finish() => new(0, []);

        public void Dispose()
        {
        }
    }
}
