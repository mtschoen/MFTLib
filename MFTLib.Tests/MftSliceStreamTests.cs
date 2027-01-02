using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The streaming parse a block production consumes: the native sink exports, the slices they deliver, a callback
///     failure, a consumer that stops early, and the native structs the sink shares with managed code.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed unsafe partial class MftSliceStreamTests : IDisposable
{
    // 70,000 one-KiB records: a first 64 MiB chunk the dump reads as concurrent parts, then a smaller serial chunk.
    const ulong TwoChunkRecordCount = 70_000;

    TempDirectory _tempDirectory = null!;
    string TemporaryDirectoryPath => _tempDirectory.Path;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = new TempDirectory("mftlib-slice-stream");
    }

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        MFTLibNative.Hooks.ResetToDefaults();
        FileUtilities.Hooks.ResetToDefaults();
        _tempDirectory.Dispose();
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void Slices_OfATwoChunkDump_AreTheRecordsOfAWholeResultParse()
    {
        var path = WriteSynthetic(TwoChunkRecordCount);
        var expected = DirectParse.ParseFile(path, out _).Select(Describe).ToArray();
        var progress = new List<MftScanProgress>();

        using var input = MftDumpInput.Open(path);
        using var stream = input.OpenSliceStream(new DirectProgress<MftScanProgress>(progress.Add), null,
            TestContext.CancellationToken);
        var streamed = new List<string>();
        foreach (var slice in stream.Slices())
        {
            streamed.AddRange(Decode(slice));
            slice.Return();
        }

        var completion = stream.Finish();

        Assert.AreSequenceEqual(expected, streamed.ToArray());
        Assert.AreEqual(0L, completion.RecordsOmitted);
        Assert.AreEqual((long)TwoChunkRecordCount, progress[^1].RecordsScanned);
        Assert.AreEqual((long)TwoChunkRecordCount, progress[^1].TotalRecords);
        Assert.IsGreaterThan(1, progress.Count, "each chunk reports progress");
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void DumpExport_WithoutACompleteSink_FailsWithoutParsing()
    {
        var path = WriteSynthetic(20);
        using var input = MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(path), out _);
        var incomplete = new MftParseSink { Slice = IntPtr.Zero, Extensions = new IntPtr(1), Context = IntPtr.Zero };

        foreach (var sink in new[] { IntPtr.Zero, (IntPtr)(&incomplete) })
        {
            var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
                new MftResult(MFTLibNative.ParseMftDumpInputStreaming(input, 64, IntPtr.Zero, default, sink)));
            Assert.AreEqual("Dump input or sink is invalid", failure.Message);
        }
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void VolumeExport_WithoutACompleteSink_FailsBeforeReadingTheHandle()
    {
        using var handle = File.OpenHandle(WriteSynthetic(20));
        var incomplete = new MftParseSink { Slice = new IntPtr(1), Extensions = IntPtr.Zero, Context = IntPtr.Zero };

        foreach (var sink in new[] { IntPtr.Zero, (IntPtr)(&incomplete) })
        {
            var failure = Assert.ThrowsExactly<InvalidOperationException>(() => new MftResult(
                MFTLibNative.Hooks._parseMftRecordsStreaming(handle, false, 64, IntPtr.Zero, default, sink)));
            Assert.AreEqual("Parse sink is invalid", failure.Message);
        }
    }

    [TestMethod]
    public void VolumeStream_ResultAllocationFails_FinishReportsTheNativeFailure()
    {
        var path = Path.Combine(TemporaryDirectoryPath, "volume.img");
        SyntheticNtfsImage.Write(path, MftDumpFixture.Standard());
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(1024);
        FileUtilities.Hooks._getVolumeHandle = _ => File.OpenHandle(path);
        using var volume = MftVolume.Open(new VolumeKey('C'), bufferSizeRecords: 4);
        NativeTestHooks.NativeSetAllocFailCountdown(1);
        using var stream = volume.OpenSliceStream(null, null, new MftScanOptions(), TestContext.CancellationToken);
        var sliceCount = 0;
        foreach (var slice in stream.Slices())
        {
            slice.Return();
            sliceCount++;
        }

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => stream.Finish());

        Assert.AreEqual("ParseMftRecordsStreaming returned null", failure.Message);
        Assert.AreEqual(0, sliceCount);
    }

    [TestMethod]
    [DataRow("slice", typeof(OverflowException), null)]
    [DataRow("extension", typeof(OverflowException), null)]
    [DataRow("links", typeof(InvalidOperationException), "link stride")]
    public void Finish_AfterACallbackFailure_ThrowsThatFailureRatherThanTheCancellationItCaused(
        string callback, Type exceptionType, string? messageFragment)
    {
        var returned = new List<int>();
        using var volume = OpenFakeVolume((_, _, _, _, _, sinkAddress) =>
        {
            var sink = *(MftParseSink*)sinkAddress;
            // A count past what a managed array holds makes the copy throw inside the callback.
            returned.Add(callback switch
            {
                "slice" => ((delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, ushort*, ulong, int>)sink.Slice)(
                    sink.Context, null, ulong.MaxValue, null, 0),
                "extension" => ((delegate* unmanaged[Cdecl]<IntPtr, MftExtensionDataSize*, ulong, int>)sink.Extensions)(
                    sink.Context, null, ulong.MaxValue),
                "links" => ((delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, uint, ushort*, ulong, int>)sink.Links)(
                    sink.Context, null, 0, MFTLibNative.NativeCompactLinkSize + 2, null, 0),
                _ => throw new ArgumentOutOfRangeException(nameof(callback))
            });
            return CancelledResult();
        });
        using var stream = volume.OpenSliceStream(null, null, new MftScanOptions(), TestContext.CancellationToken);

        Assert.IsEmpty(stream.Slices().ToArray());
        var failure = Assert.Throws<Exception>(() => stream.Finish());
        Assert.AreEqual(exceptionType, failure.GetType());
        if (messageFragment is not null)
        {
            Assert.Contains(messageFragment, failure.Message);
        }
        Assert.AreSequenceEqual([1], returned.ToArray(), "the failing callback stops the parse");
    }

    [TestMethod]
    public void Dispose_BeforeTheLastSlice_StopsTheParseAtItsNextSlice()
    {
        const int offeredSlices = 1000;
        var offered = 0;
        var stopped = false;
        var lateReturn = 0;
        var lateLinkReturn = 0;
        var record = new PinnedSlice(MftParsedSlice.Pack([new MftRecord(7, 5, new MftRecordFields(1), "a")]));
        try
        {
            var entries = record.Entries;
            var strings = record.Strings;
            using var volume = OpenFakeVolume((_, _, _, _, _, sinkAddress) =>
            {
                var sink = *(MftParseSink*)sinkAddress;
                var deliver = (delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, ushort*, ulong, int>)sink.Slice;
                while (offered < offeredSlices && !stopped)
                {
                    offered++;
                    stopped = deliver(sink.Context, entries, 1, strings, 1) != 0;
                }

                if (stopped)
                {
                    lateReturn = deliver(sink.Context, null, ulong.MaxValue, null, 0);
                    var deliverLinks = (delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, uint, ushort*, ulong, int>)sink.Links;
                    lateLinkReturn = deliverLinks(sink.Context, null, ulong.MaxValue, MFTLibNative.NativeCompactLinkSize, null, 0);
                }

                return CancelledResult();
            });
            var stream = volume.OpenSliceStream(null, null, new MftScanOptions(), TestContext.CancellationToken);

            stream.Slices().First().Return();
            stream.Dispose();
            Assert.ThrowsExactly<OperationCanceledException>(() => stream.Finish());
        }
        finally
        {
            // The stream's disposal waited for the parse, so nothing reads the pinned slice any more.
            record.Dispose();
        }

        Assert.IsTrue(stopped, "the parse saw the stop");
        Assert.AreEqual(1, lateReturn, "a slice arriving after stop returns 1 before copying");
        Assert.AreEqual(1, lateLinkReturn, "links arriving after stop return 1 before copying");
        Assert.IsLessThan(offeredSlices, offered, "the parse stopped long before its last slice");
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void WriteToBlock_WhenTheNameEntriesRunOut_StopsTheStreamedDumpWithoutIndexing()
    {
        var path = WriteSynthetic(TwoChunkRecordCount);
        using var block = TestBlocks.Create(producer: ProducerKind.Mft,
            slotCapacity: (uint)TwoChunkRecordCount, namePoolCapacity: 4096, nameEntryCapacity: 8, volumeSerial: 0, rootRow: 5,
            deleteOnClose: true);
        var phases = new List<BlockScanPhase>();

        using var input = MftDumpInput.Open(path);
        using (var stream = input.OpenSliceStream(null, null, TestContext.CancellationToken))
        {
            MftBlockScan.WriteToBlock(block, new BlockStamp(default, new FakeTimeProvider()), stream, new MftScanOptions(),
                new BlockWriteReporting(new DirectProgress<BlockWriteProgress>(
                    sample => phases.Add(sample.Phase)), null), TestContext.CancellationToken);
        }

        var header = block.Header;
        Assert.IsTrue(BlockLayout.RetryGrowsCapacity(in header),
            $"exhausted {header.IsCapacityExhausted}, rows {header.RowCount} of {header.SlotCapacity}, pool {header.NamePoolUsed} of {header.NamePoolCapacity}, entries {header.NameEntryCount} of {header.NameEntryCapacity}");
        Assert.IsEmpty(phases, "a block its producer re-runs is never indexed");
    }

    [TestMethod]
    [DataRow(true, DisplayName = "the slice callback stops")]
    [DataRow(false, DisplayName = "the extension callback stops")]
    [TestCategory("DumpFile")]
    public void DumpParse_WhenTheSinkStops_ReportsCancelledAndDeliversNothingMore(bool stopAtFirstSlice)
    {
        var path = WriteSynthetic(2000);
        using var input = MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(path), out _);
        var script = new StoppingSink { StopAtFirstSlice = stopAtFirstSlice };
        var context = GCHandle.Alloc(script);
        try
        {
            delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, ushort*, ulong, int> slice = &StoppingSink.OnSlice;
            delegate* unmanaged[Cdecl]<IntPtr, MftExtensionDataSize*, ulong, int> extensions = &StoppingSink.OnExtensions;
            var sink = new MftParseSink
            {
                Slice = (IntPtr)slice,
                Extensions = (IntPtr)extensions,
                Links = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, uint, ushort*, ulong, int>)&RejectUnexpectedLinks,
                Context = GCHandle.ToIntPtr(context)
            };
            var sinkAddress = (IntPtr)(&sink);

            var cancelled = Assert.ThrowsExactly<OperationCanceledException>(() =>
                new MftResult(MFTLibNative.ParseMftDumpInputStreaming(input, 64, IntPtr.Zero, default, sinkAddress)));

            Assert.AreEqual("Parse cancelled", cancelled.Message);
        }
        finally
        {
            context.Free();
        }

        if (stopAtFirstSlice)
        {
            Assert.AreSequenceEqual(["slice"], script.Events.ToArray(), "nothing is delivered after the stopping slice");
            return;
        }

        Assert.IsGreaterThan(1, script.Events.Count(@event => @event == "slice"), "the records arrived in several slices");
        Assert.AreEqual("extensions", script.Events[^1], "the extension data sizes are the last delivery");
        Assert.AreEqual(1, script.Events.Count(@event => @event == "extensions"), "the sink was asked once");
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void VolumeParse_ThroughTheStreamingExport_DeliversTheRowsOfTheWholeResultParse()
    {
        using var volume = NativeTestHooks.OpenMemoryVolume(SyntheticNtfsImage.Build(2000));
        using var whole = new MftResult(MFTLibNative.Hooks._parseMftRecordsWithProgress(volume.Handle, false, 64,
            IntPtr.Zero, default));
        var expected = whole.ToRecords().Select(Describe).ToArray();
        var collected = new CollectingSink();
        var context = GCHandle.Alloc(collected);
        try
        {
            delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, ushort*, ulong, int> slice = &CollectingSink.OnSlice;
            delegate* unmanaged[Cdecl]<IntPtr, MftExtensionDataSize*, ulong, int> extensions = &CollectingSink.OnExtensions;
            var sink = new MftParseSink
            {
                Slice = (IntPtr)slice,
                Extensions = (IntPtr)extensions,
                Links = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, uint, ushort*, ulong, int>)&RejectUnexpectedLinks,
                Context = GCHandle.ToIntPtr(context)
            };

            using var streamed = new MftResult(MFTLibNative.Hooks._parseMftRecordsStreaming(volume.Handle, false, 64,
                IntPtr.Zero, default, (IntPtr)(&sink)));

            Assert.AreEqual(0UL, streamed.UsedRecords, "a streamed result carries no entries");
        }
        finally
        {
            context.Free();
        }

        Assert.IsGreaterThan(1, expected.Length);
        Assert.AreSequenceEqual(expected, collected.Rows.ToArray());
        Assert.AreEqual(1, collected.ExtensionCalls, "the extension data sizes arrive once, after every slice");
    }

    [TestMethod]
    public void VolumeParse_RecordsAcrossRuns_StreamsEveryRecordAndCompletesProgressOnce()
    {
        var path = Path.Combine(TemporaryDirectoryPath, "straddled.img");
        NativeMftProcessingTests.WriteStraddledImage(path, [(3, 0), (9, 1)]);
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(NativeMftProcessingTests.StraddledRecordSize);
        using var volume = NativeTestHooks.OpenMemoryVolume(File.ReadAllBytes(path));
        var progress = new List<MftScanProgress>();
        using var registration = new NativeProgressRegistration(new SynchronousProgress<MftScanProgress>(progress.Add));
        var collected = new CollectingSink();
        var context = GCHandle.Alloc(collected);
        try
        {
            delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, ushort*, ulong, int> slice = &CollectingSink.OnSlice;
            delegate* unmanaged[Cdecl]<IntPtr, MftExtensionDataSize*, ulong, int> extensions = &CollectingSink.OnExtensions;
            var sink = new MftParseSink
            {
                Slice = (IntPtr)slice,
                Extensions = (IntPtr)extensions,
                Links = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, byte*, ulong, uint, ushort*, ulong, int>)&RejectUnexpectedLinks,
                Context = GCHandle.ToIntPtr(context)
            };

            using var streamed = new MftResult(MFTLibNative.Hooks._parseMftRecordsStreaming(volume.Handle, false, 2,
                IntPtr.Zero, registration.Callback, (IntPtr)(&sink)));
            Assert.AreEqual(0UL, streamed.UsedRecords);
        }
        finally
        {
            context.Free();
        }

        Assert.AreSequenceEqual(Enumerable.Range(1, 5).Select(number => $"f{number}.bin").ToArray(),
            collected.Rows.Select(row => row.Split('|')[^1]).Where(name => name.StartsWith('f')).ToArray());
        Assert.AreEqual(6L, progress[^1].RecordsScanned);
        Assert.AreEqual(6L, progress[^1].TotalRecords);
        Assert.AreEqual(1, progress.Count(sample => sample.RecordsScanned == 6));
    }

    [TestMethod]
    public void NativeSinkStructs_HaveTheNativeLayout()
    {
        Assert.AreEqual(18, sizeof(MftExtensionDataSize));
        Assert.AreEqual(4 * IntPtr.Size, sizeof(MftParseSink));
        Assert.AreEqual(8, (int)Marshal.OffsetOf<MftExtensionDataSize>(nameof(MftExtensionDataSize.Size)));
        Assert.AreEqual(16, (int)Marshal.OffsetOf<MftExtensionDataSize>(nameof(MftExtensionDataSize.BaseSequenceNumber)));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static int RejectUnexpectedLinks(IntPtr context, byte* links, ulong count, uint stride, ushort* strings,
        ulong units) => 1;

    string WriteSynthetic(ulong recordCount)
    {
        var path = Path.Combine(TemporaryDirectoryPath, Guid.NewGuid().ToString("N") + ".mft");
        MftVolume.GenerateSyntheticMFT(path, recordCount);
        return path;
    }

    static MftVolume OpenFakeVolume(Func<SafeHandle, bool, uint, IntPtr, NativeProgressCallback, IntPtr, IntPtr> parse)
    {
        MFTLibNative.Hooks._parseMftRecordsStreaming = parse;
        MFTLibNative.Hooks._freeMftResult = Marshal.FreeHGlobal;
        FileUtilities.Hooks._getVolumeHandle = _ => FakeVolumeHandle.Create();
        return MftVolume.Open(new VolumeKey('C'));
    }

    static IntPtr CancelledResult()
    {
        var result = Marshal.AllocHGlobal(Marshal.SizeOf<MftParseResult>());
        Marshal.StructureToPtr(new MftParseResult
        {
            ErrorMessage = "Parse cancelled",
            EntryStride = MFTLibNative.NativeCompactEntrySize,
            Cancelled = 1
        }, result, false);
        return result;
    }

    // The fields a whole-result record and a packed entry share, with the root's empty name read as a record reads it.
    static string Describe(MftRecord record) => string.Join('|', record.RecordNumber, record.ParentRecordNumber,
        record.Flags, record.FileAttributes, record.Size, record.ModifiedFileTime, record.SequenceNumber,
        record.ParentSequenceNumber, record.FileName);

    static List<string> Decode(MftParsedSlice slice)
    {
        var described = new List<string>(slice.EntryCount);
        fixed (byte* table = slice.Entries)
        {
            for (var index = 0; index < slice.EntryCount; index++)
            {
                var entry = new MftPackedEntry(table + (index * (int)MFTLibNative.NativeCompactEntrySize));
                var name = new string(slice.Strings, (int)entry.StringOffset, entry.StringLength);
                described.Add(string.Join('|', entry.RecordNumber, entry.ParentRecordNumber, entry.Flags,
                    (FileAttributes)entry.FileAttributes, entry.Size, entry.ModifiedFileTime, entry.SequenceNumber,
                    entry.ParentSequenceNumber, name.Length == 0 && entry.RecordNumber == 5 ? "." : name));
            }
        }

        return described;
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void Slices_ASecondCall_AndFinishBeforeAnyStart_AreRefused()
    {
        var path = WriteSynthetic(20);
        using var input = MftDumpInput.Open(path);
        using var stream = input.OpenSliceStream(null, null, TestContext.CancellationToken);

        var neverStarted = Assert.ThrowsExactly<InvalidOperationException>(() => stream.Finish());
        var slices = stream.Slices();
        var alreadyStarted = Assert.ThrowsExactly<InvalidOperationException>(() => stream.Slices());
        foreach (var slice in slices)
        {
            slice.Return();
        }

        Assert.Contains("never started", neverStarted.Message);
        Assert.Contains("already started", alreadyStarted.Message);
        Assert.AreEqual(0L, stream.Finish().RecordsOmitted);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void Dispose_OfAStreamThatNeverStarted_ReleasesItWithoutParsing()
    {
        var path = WriteSynthetic(20);
        using var input = MftDumpInput.Open(path);
        var stream = input.OpenSliceStream(null, null, TestContext.CancellationToken);

        stream.Dispose();

        using var again = input.OpenSliceStream(null, null, TestContext.CancellationToken);
        foreach (var slice in again.Slices())
        {
            slice.Return();
        }

        Assert.AreEqual(0L, again.Finish().RecordsOmitted, "the input is still readable after an unstarted stream was released");
    }

    [TestMethod]
    public void QueryLinks_WithoutALiveVolume_ExplainsWhyNoLayoutIsAvailable()
    {
        using var stream = new MftSliceStream(default, null, null, null, MftRowValidation.Dump,
            TestContext.CancellationToken);

        var failure = Assert.ThrowsExactly<NotSupportedException>(() =>
            stream.QueryLinks(8, TestContext.CancellationToken));

        Assert.Contains("dump has no live file layout", failure.Message);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void TimingsAndTotalRecords_RequireSuccessfulFinishAndReportParseCounters()
    {
        const ulong recordCount = 256;
        var path = WriteSynthetic(recordCount);
        using var input = MftDumpInput.Open(path);

        using (var unstarted = input.OpenSliceStream(null, null, TestContext.CancellationToken))
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = unstarted.Timings);
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = unstarted.TotalRecords);
        }

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            using var cancelled = input.OpenSliceStream(null, null, cts.Token);
            foreach (var slice in cancelled.Slices())
            {
                slice.Return();
            }

            Assert.ThrowsExactly<OperationCanceledException>(() => cancelled.Finish());
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = cancelled.Timings);
            Assert.ThrowsExactly<InvalidOperationException>(() => _ = cancelled.TotalRecords);
        }

        using var stream = input.OpenSliceStream(null, null, TestContext.CancellationToken);
        foreach (var slice in stream.Slices())
        {
            slice.Return();
        }

        stream.Finish();
        var timings = stream.Timings;
        Assert.AreEqual(recordCount, stream.TotalRecords);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.Zero, timings.NativeTotal);
        Assert.IsGreaterThanOrEqualTo(timings.NativeIo, timings.NativeTotal);
        Assert.IsGreaterThanOrEqualTo(timings.NativeFixup, timings.NativeTotal);
        Assert.IsGreaterThanOrEqualTo(timings.NativeParse, timings.NativeTotal);
    }
}
