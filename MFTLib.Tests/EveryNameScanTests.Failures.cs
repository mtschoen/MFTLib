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

    [TestMethod]
    public void WholeResult_CancelledAfterTheLastChunk_DiscardsAllNames()
    {
        using var control = new ParseControlBlock(1);

        var failure = Assert.ThrowsExactly<OperationCanceledException>(() =>
            ParseWholeResultAtLastChunk(HardLinkVolume.Build(HardLinkVolume.Records()), control,
                control.RequestCancel).Dispose());

        Assert.AreEqual("Parse cancelled", failure.Message);
    }

    [TestMethod]
    public void WholeResult_LinkRowsOutgrowTheEntryArray_AllocationFailureDiscardsAllNames()
    {
        const int recordCount = 8192;
        using var control = new ParseControlBlock(1);

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            ParseWholeResultAtLastChunk(HardLinkVolume.Build(ManyExtensionNames(), recordCount), control,
                () => NativeTestHooks.NativeSetAllocFailCountdown(1)).Dispose());

        Assert.AreEqual("Failed to grow entry array", failure.Message);
    }

    static MftResult ParseWholeResultAtLastChunk(byte[] records, ParseControlBlock control, Action onLastChunk)
    {
        using var volume = NativeTestHooks.OpenMemoryVolume(SyntheticNtfsImage.Build(records));
        var recordCount = records.Length / 1024;
        using var progress = new NativeProgressRegistration(new SynchronousProgress<MftScanProgress>(sample =>
        {
            if (sample.RecordsScanned == recordCount)
            {
                onLastChunk();
            }
        }));

        var pointer = MFTLibNative.Hooks._parseMftRecordsWithProgress(volume.Handle, false, 1024,
            control.Pointer, progress.Callback);
        Assert.AreNotEqual(IntPtr.Zero, pointer);
        return new MftResult(pointer);
    }

    [TestMethod]
    [DataRow(2, 1, 1, 0, DisplayName = "stop after base-record links")]
    [DataRow(3, 2, 1, 0, DisplayName = "stop after bases named by an extension")]
    [DataRow(4, 2, 1, 1, DisplayName = "stop after extension sizes, before extension links")]
    public unsafe void Volume_SinkStopsBeforeExtensionLinks_DoesNotDeliverAnythingElse(int stopOnDelivery,
        int slices, int links, int sizes)
    {
        using var control = new ParseControlBlock(1);
        using var volume = NativeTestHooks.OpenMemoryVolume(
            SyntheticNtfsImage.Build(HardLinkVolume.Build(HardLinkVolume.Records())));
        var deliveries = new SinkDeliveries { _stopOnDelivery = stopOnDelivery };
        delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, ushort*, ulong, int> slice = &ObserveSlice;
        delegate* unmanaged[Cdecl]<IntPtr, MftExtensionDataSize*, ulong, int> extensions = &ObserveSizes;
        delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, uint, ushort*, ulong, int> link = &ObserveLinks;
        var sink = new MftParseSink
        {
            Slice = (IntPtr)slice,
            Extensions = (IntPtr)extensions,
            Links = (IntPtr)link,
            Context = (IntPtr)(&deliveries)
        };
        var sinkAddress = (IntPtr)(&sink);

        Assert.ThrowsExactly<OperationCanceledException>(() => new MftResult(
            MFTLibNative.Hooks._parseMftRecordsStreaming(volume.Handle, false, HardLinkVolume.RecordCount,
                control.Pointer, default, sinkAddress), TestContext.CancellationToken));

        Assert.AreEqual((slices, links, sizes), (deliveries._slices, deliveries._links, deliveries._sizes));
    }

    struct SinkDeliveries
    {
        internal int _stopOnDelivery;
        internal int _slices;
        internal int _links;
        internal int _sizes;

        internal readonly int StopIfRequested() => _slices + _links + _sizes >= _stopOnDelivery ? 1 : 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe int ObserveSlice(IntPtr context, byte* entries, ulong entryCount, ushort* strings, ulong units)
    {
        var deliveries = (SinkDeliveries*)context;
        deliveries->_slices++;
        return deliveries->StopIfRequested();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe int ObserveSizes(IntPtr context, MftExtensionDataSize* sizes, ulong count)
    {
        var deliveries = (SinkDeliveries*)context;
        deliveries->_sizes++;
        return deliveries->StopIfRequested();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static unsafe int ObserveLinks(IntPtr context, byte* links, ulong count, uint stride, ushort* strings, ulong units)
    {
        var deliveries = (SinkDeliveries*)context;
        deliveries->_links++;
        return deliveries->StopIfRequested();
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
            Link(8, 1, 8, "under file"), Link(40, 1, 5, "past every row"), Link(8, 2, 5, "stale"));

        var result = MftBlockRowWriter.Write(new BlockWriter(block), source,
            new MftScanOptions(), null, TestContext.CancellationToken, sink);

        Assert.AreEqual(3L, result.SkippedRecordCount);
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
    public unsafe void CopyLinksFromNative_AnotherStride_IsAnAbiMismatch()
    {
        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            MftParsedSlice.CopyLinksFromNative(null, 0, MFTLibNative.NativeCompactLinkSize + 2, null, 0));

        Assert.Contains("link stride", failure.Message);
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

    // One file row followed by link slices and no extension data sizes slice.
    sealed class LinkSource(params MftParsedSlice[] links) : IMftSliceSource
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices() =>
        [
            MftParsedSlice.Pack([new MftRecord(5, 5, new MftRecordFields(3, 0, 0, 0, 1, 5), "."),
                new MftRecord(8, 5, new MftRecordFields(1, 0, 0, 0, 1, 5), "file")]),
            .. links
        ];

        public MftSliceCompletion Finish() => new(0, []);

        public void Dispose()
        {
        }
    }
}
