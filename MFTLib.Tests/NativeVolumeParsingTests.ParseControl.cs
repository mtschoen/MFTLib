using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The parse control block: the thread allowance each chunk reads, and the cancellation flag read
// before each chunk read, after each chunk's parse, and between 4096-record sub-slices.
// Every case parses a synthetic NTFS image in 64-record chunks, so several chunks run and the
// progress callback (fired after each chunk is parsed) can only affect the chunks after it.
public partial class NativeVolumeParsingTests
{
    const int ImageRecordCount = 1024;
    const int ImageChunkCount = ImageRecordCount / 64;

    static uint NativeHardwareThreadCount => NativeTestHooks.NativeGetNativeHardwareThreadCount();

    [TestMethod]
    public void NativeHardwareThreadCount_IsIndependentOfMaximumThreadCap()
    {
        var nativeHardwareThreadCount = NativeTestHooks.NativeGetNativeHardwareThreadCount();
        Console.WriteLine($"Native hardware threads: {nativeHardwareThreadCount}; managed processors: {Environment.ProcessorCount}");
        Assert.IsGreaterThanOrEqualTo(1u, nativeHardwareThreadCount);

        NativeTestHooks.NativeSetMaxThreads(1);
        Assert.AreEqual(nativeHardwareThreadCount, NativeTestHooks.NativeGetNativeHardwareThreadCount());

        NativeTestHooks.NativeResetTestState();
        Assert.AreEqual(nativeHardwareThreadCount, NativeTestHooks.NativeGetNativeHardwareThreadCount());
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_AllowanceNull_EveryChunkUsesEveryCore()
    {
        WithImage(ImageRecordCount, image =>
        {
            var result = ParseImageWithoutControl(image);

            Assert.AreEqual(0u, result.Cancelled);
            AssertEveryChunkUsed(NativeHardwareThreadCount);
        });
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_AllowanceTwo_EveryChunkUsesAtMostTwoThreads()
    {
        AssertAllowanceGivesEveryChunk(2, Math.Min(2u, NativeHardwareThreadCount));
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_AllowanceAboveCores_ClampsToCores()
    {
        AssertAllowanceGivesEveryChunk((int)NativeHardwareThreadCount + 5, NativeHardwareThreadCount);
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_AllowanceZero_MeansEveryCore()
    {
        AssertAllowanceGivesEveryChunk(0, NativeHardwareThreadCount);
    }

    [TestMethod]
    [DataRow(4, 1u)]
    [DataRow(1, 2u)]
    public void ParseMftRecordsWithProgress_MaximumThreadCapNeverRaisesTheAllowance(int allowance, uint maximum)
    {
        NativeTestHooks.NativeSetMaxThreads(maximum);
        AssertAllowanceGivesEveryChunk(allowance, Math.Min((uint)allowance, maximum));
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_AllowanceLoweredFromProgressCallback_LaterChunksUseTheNewCount()
    {
        AssertAllowanceChangedAfterFirstChunk((int)NativeHardwareThreadCount, 1);
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_AllowanceRaisedFromProgressCallback_LaterChunksUseTheNewCount()
    {
        AssertAllowanceChangedAfterFirstChunk(1, (int)NativeHardwareThreadCount);
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_CancelledBeforeFirstChunk_ReturnsCancelledWithoutReading()
    {
        WithImage(ImageRecordCount, image =>
        {
            using var control = new ParseControlBlock();
            control.RequestCancel();
            var progressCalls = 0;
            // Reads 1 and 2 are the boot sector and record 0; read 3 would be the first chunk.
            NativeTestHooks.NativeSetReadFailCountdown(3);

            var result = ParseImage(image, control, (_, _, _) => progressCalls++);

            AssertCancelled(result);
            Assert.AreEqual(0, progressCalls);
            Assert.IsEmpty(ParseControlBlock.ChunkThreadCounts(), "No chunk may be parsed");
            // The countdown is still armed only if no chunk was read, so the next parse's first
            // read (its boot sector) is the one that fails.
            Assert.Contains("boot sector", ParseImageWithoutControl(image).ErrorMessage);
        });
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_CancelledFromProgressCallback_StopsAfterThatChunk()
    {
        WithImage(ImageRecordCount, image =>
        {
            using var control = new ParseControlBlock();
            var parsingCalls = 0;

            var result = ParseImage(image, control, (block, _, _) =>
            {
                if (++parsingCalls == 1)
                {
                    block.RequestCancel();
                }
            });

            AssertCancelled(result);
            Assert.AreEqual(1, parsingCalls);
            Assert.HasCount(1, ParseControlBlock.ChunkThreadCounts());
        });
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_CancelledDuringChunkParse_JoinsTheReadAndStopsBeforeReporting()
    {
        // One thread and 64-record chunks, so the cancellation checks run in a fixed order: 1 before
        // the first read, 2 at the top of the first chunk, 3 before its only sub-slice, 4 after its
        // parse, while the next chunk's read runs. The countdown trips check 4.
        WithImage(ImageRecordCount, image =>
        {
            using var control = new ParseControlBlock(1);
            var progressCalls = 0;
            NativeTestHooks.NativeSetCancelCheckCountdown(4);

            var result = ParseImage(image, control, (_, _, _) => progressCalls++);

            AssertCancelled(result);
            Assert.AreEqual(0, progressCalls, "The parse must stop before reporting the chunk");
            Assert.AreSequenceEqual([1u], ParseControlBlock.ChunkThreadCounts());
        });
    }

    [TestMethod]
    public void ParseMftRecordsWithProgress_CancelledBetweenWorkerSubSlices_StopsTheChunk()
    {
        if (NativeHardwareThreadCount < 2)
        {
            Assert.Inconclusive("Needs two parse workers");
        }

        // One 16384-record chunk on two workers, each checking before each of its two 4096-record
        // sub-slices: checks 1 and 2 precede the chunk, 3 to 6 are the workers', 7 follows the
        // parse. Each worker's second check follows its first, so the sixth check is always a
        // check between two sub-slices of one worker; it is the only one that trips.
        WithImage(16384, image =>
        {
            using var control = new ParseControlBlock(2);
            var progressCalls = 0;
            NativeTestHooks.NativeSetCancelCheckCountdown(6);

            var result = ParseImage(image, control, (_, _, _) => progressCalls++, 16384);

            AssertCancelled(result);
            Assert.AreEqual(0, progressCalls);
            Assert.AreSequenceEqual([2u], ParseControlBlock.ChunkThreadCounts());
        });
    }

    static void AssertAllowanceGivesEveryChunk(int allowance, uint expected)
    {
        WithImage(ImageRecordCount, image =>
        {
            using var control = new ParseControlBlock(allowance);
            ParseImage(image, control);
            AssertEveryChunkUsed(expected);
        });
    }

    static void AssertAllowanceChangedAfterFirstChunk(int initialAllowance, int laterAllowance)
    {
        WithImage(ImageRecordCount, image =>
        {
            using var control = new ParseControlBlock(initialAllowance);
            var parsingCalls = 0;
            ParseImage(image, control, (block, _, _) =>
            {
                if (++parsingCalls == 1)
                {
                    block.Allowance = laterAllowance;
                }
            });

            var counts = ParseControlBlock.ChunkThreadCounts();
            Assert.HasCount(ImageChunkCount, counts);
            Assert.AreEqual((uint)initialAllowance, counts[0], "The chunk the callback followed keeps its count");
            Assert.AreSequenceEqual(
                [.. Enumerable.Repeat((uint)laterAllowance, ImageChunkCount - 1)], counts[1..]);
        });
    }

    static void AssertEveryChunkUsed(uint expected)
    {
        Assert.AreSequenceEqual(
            [.. Enumerable.Repeat(expected, ImageChunkCount)], ParseControlBlock.ChunkThreadCounts());
    }

    static void AssertCancelled(MftParseResult result)
    {
        Assert.AreEqual(1u, result.Cancelled);
        Assert.AreEqual("Parse cancelled", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords);
        Assert.AreEqual(IntPtr.Zero, result.Entries);
    }

    // The synthetic images, built once per record count: the parses only read them.
    static readonly Lazy<byte[]> SmallImage = new(() => SyntheticNtfsImage.Build(ImageRecordCount));
    static readonly Lazy<byte[]> LargeImage = new(() => SyntheticNtfsImage.Build(16384));

    static void WithImage(int recordCount, Action<byte[]> test)
    {
        test(recordCount == ImageRecordCount ? SmallImage.Value : LargeImage.Value);
    }

    delegate void ControlProgressObserver(ParseControlBlock control, ulong scanned, ulong total);

    // Parses the image through the volume export with the given control block, handing that block
    // to onProgress with each progress callback, and returns a copy of the freed result's header.
    static MftParseResult ParseImage(byte[] image, ParseControlBlock control,
        ControlProgressObserver? onProgress = null, uint bufferSizeRecords = 64)
    {
        using var registration = new NativeProgressRegistration(new SynchronousProgress<MftScanProgress>(
            sample => onProgress?.Invoke(control, (ulong)sample.RecordsScanned, (ulong)sample.TotalRecords)));
        return ParseVolumeExport(image, control.Pointer, registration.Callback, bufferSizeRecords);
    }

    static MftParseResult ParseImageWithoutControl(byte[] image)
    {
        return ParseVolumeExport(image, IntPtr.Zero, default, 64);
    }

    static MftParseResult ParseVolumeExport(byte[] image, IntPtr control,
        NativeProgressCallback callback, uint bufferSizeRecords)
    {
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(1024);
        using var volume = NativeTestHooks.OpenMemoryVolume(image);
        var resultPointer = MFTLibNative.Hooks._parseMftRecordsWithProgress(
            volume.Handle, false, bufferSizeRecords, control, callback);
        Assert.AreNotEqual(IntPtr.Zero, resultPointer);
        try
        {
            return Marshal.PtrToStructure<MftParseResult>(resultPointer);
        }
        finally
        {
            MFTLibNative.Hooks._freeMftResult(resultPointer);
        }
    }
}
