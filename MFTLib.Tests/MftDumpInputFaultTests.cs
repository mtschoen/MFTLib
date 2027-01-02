using System.Runtime.InteropServices;
using System.Text;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The failures of a dump input that only an injected fault reaches: a read the platform fails,
///     an allocation that fails, an unreadable size, a mismatched native library, and the native
///     exports called with nothing to work on.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("DumpFile")]
public sealed class MftDumpInputFaultTests : IDisposable
{
    TempDirectory _tempDirectory = null!;
    string TemporaryDirectoryPath => _tempDirectory.Path;
    string _path = null!;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = new TempDirectory("mftlib-dump", create: false);
        _path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
    }

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        MFTLibNative.Hooks.ResetToDefaults();
        _tempDirectory.Dispose();
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    [DataRow(4)]
    [TestCategory("Smoke")]
    public void Parse_AChunkReadFails_FailsAsIncompleteInsteadOfEndingEarly(int failingRead)
    {
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetReadFailCountdown(failingRead);

        var failure = MftDumpInputTests.ParseThrows<InvalidDataException>(input,
            new MftFileScanOptions(BufferSizeRecords: 4));

        Assert.AreEqual(MftDumpInputTests.IncompleteMessage, failure.Message);
    }

    [TestMethod]
    public void Parse_AfterAFailedParse_ReadsTheWholeFileAgain()
    {
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetReadFailCountdown(2);
        MftDumpInputTests.ParseThrows<InvalidDataException>(input, new MftFileScanOptions(BufferSizeRecords: 4));

        using var result = input.Parse(new MftFileScanOptions(BufferSizeRecords: 4));

        Assert.AreEqual(7UL, result.UsedRecords);
    }

    [TestMethod]
    public void Open_HeaderReadFailsOnThePlatform_IsRejectedAsIncomplete()
    {
        NativeTestHooks.NativeSetFailPlatformRead(1);

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => MftDumpInput.Open(_path));

        Assert.AreEqual(MftDumpInputTests.IncompleteMessage, failure.Message);
    }

    [TestMethod]
    public void Parse_ChunkReadFailsOnThePlatform_FailsAsIncomplete()
    {
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetFailPlatformRead(2);

        var failure = MftDumpInputTests.ParseThrows<InvalidDataException>(input,
            new MftFileScanOptions(BufferSizeRecords: 4));

        Assert.AreEqual(MftDumpInputTests.IncompleteMessage, failure.Message);
    }

    [TestMethod]
    public void Open_SizeCannotBeRead_ThrowsIOException()
    {
        NativeTestHooks.NativeSetFailFileSize(1);

        var failure = Assert.ThrowsExactly<IOException>(() => MftDumpInput.Open(_path));

        Assert.AreEqual("Failed to get file size", failure.Message);
    }

    [TestMethod]
    [DataRow(1, "Failed to allocate dump input")]
    [DataRow(NativeTestHooks.DumpInputException, "Out of memory in native operation")]
    public void Open_WhenInputCannotBeCreated_ThrowsIOExceptionAndReleasesTheFile(int fault, string expected)
    {
        NativeTestHooks.NativeSetAllocFailCountdown(fault);

        var failure = Assert.ThrowsExactly<IOException>(() => MftDumpInput.Open(_path));

        Assert.AreEqual(expected, failure.Message);
        File.Delete(_path);
        Assert.IsFalse(File.Exists(_path));
    }

    [TestMethod]
    public void Open_PlatformFileAllocationFails_ReportsOpenFailure()
    {
        NativeTestHooks.NativeSetAllocFailCountdown(NativeTestHooks.FileAllocationFailure);

        var failure = Assert.ThrowsExactly<IOException>(() => MftDumpInput.Open(_path));

        Assert.StartsWith("Failed to open file. Error: ", failure.Message);
    }

    [TestMethod]
    public void Parse_PlatformFileAllocationFailsOnReopen_UsesOriginalFile()
    {
        const uint recordsPerChunk = 16 * 1024;
        using (var stream = File.OpenWrite(_path))
        {
            stream.SetLength(recordsPerChunk * 1024L);
        }
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetAllocFailCountdown(NativeTestHooks.FileAllocationFailure);
        // A single read of the full chunk succeeds; reading it in parts hits the second-read failure.
        NativeTestHooks.NativeSetFailPlatformRead(2);

        using var result = input.Parse(new MftFileScanOptions(BufferSizeRecords: recordsPerChunk));

        Assert.AreEqual(recordsPerChunk, result.TotalRecords);
        Assert.AreEqual(7UL, result.UsedRecords);
    }

    [TestMethod]
    public void Parse_ResultAllocationFails_ThrowsInvalidOperation()
    {
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetAllocFailCountdown(1);

        var failure = MftDumpInputTests.ParseThrows<InvalidOperationException>(input);

        Assert.AreEqual("ParseMftDumpInput returned null", failure.Message);
    }

    [TestMethod]
    public void Parse_SetupThrowsOutOfMemory_PreservesTheBarrierMessage()
    {
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetAllocFailCountdown(-7);

        var failure = MftDumpInputTests.ParseThrows<InvalidOperationException>(input);

        Assert.AreEqual("Out of memory in native operation", failure.Message);
    }

    [TestMethod]
    public void Parse_SetupThrowsOutOfMemory_TheInputParsesAgainOnceTheFaultIsSpent()
    {
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetAllocFailCountdown(-7);
        MftDumpInputTests.ParseThrows<InvalidOperationException>(input);

        using var result = input.Parse();

        Assert.AreEqual(16UL, result.TotalRecords);
    }

    [TestMethod]
    public void Parse_StartingADumpPartReaderFails_ReportsTheErrorAndReleasesTheFile()
    {
        const uint recordsPerChunk = 32 * 1024;
        using (var file = File.OpenWrite(_path))
        {
            file.SetLength(recordsPerChunk * 1024L);
        }

        using (var input = MftDumpInput.Open(_path))
        {
            // A 32 MiB chunk has four parts. The first two background readers start before the third fails.
            NativeTestHooks.NativeSetAllocFailCountdown(-2);

            var failure = MftDumpInputTests.ParseThrows<InvalidOperationException>(input,
                new MftFileScanOptions(BufferSizeRecords: recordsPerChunk));
            Assert.AreEqual("Native exception in operation", failure.Message);
        }

        using var reopened = File.Open(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.AreEqual(recordsPerChunk * 1024L, reopened.Length);
    }

    [TestMethod]
    [DataRow(1, "ParseMftDumpInputStreaming returned null", DisplayName = "result allocation fails")]
    [DataRow(-7, "Out of memory in native operation", DisplayName = "dump setup throws")]
    public void OpenSliceStream_AllocationFails_FinishReportsTheNativeFailure(int allocationFault, string message)
    {
        using var input = MftDumpInput.Open(_path);
        NativeTestHooks.NativeSetAllocFailCountdown(allocationFault);
        using var stream = input.OpenSliceStream(null, null, CancellationToken.None);
        var sliceCount = 0;
        foreach (var slice in stream.Slices())
        {
            slice.Return();
            sliceCount++;
        }

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => stream.Finish());

        Assert.AreEqual(message, failure.Message);
        Assert.AreEqual(0, sliceCount);
    }

    [TestMethod]
    public void Open_NativeLibraryOfAnotherAbiVersion_ThrowsBeforeOpeningTheFile()
    {
        MFTLibNative.Hooks._getMftNativeAbiVersion = () => MFTLibNative.ExpectedMftNativeAbiVersion - 1;

        var failure = Assert.ThrowsExactly<InvalidOperationException>(
            () => MftDumpInput.Open(Path.Combine(TemporaryDirectoryPath, "absent.mft")));

        Assert.Contains("ABI mismatch", failure.Message);
    }

    [TestMethod]
    public void NativeParse_WithoutAnInput_ReturnsAnErrorResult()
    {
        var resultPointer = NativeTestHooks.NativeParseMftDumpInputRaw(IntPtr.Zero, 4, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero);
        try
        {
            var result = Marshal.PtrToStructure<MftParseResult>(resultPointer);
            Assert.AreEqual("Dump input is invalid", result.ErrorMessage);
            Assert.AreEqual(0u, result.InvalidInput);
            Assert.AreEqual(MFTLibNative.NativeCompactEntrySize, result.EntryStride);
        }
        finally
        {
            MFTLibNative.Hooks._freeMftResult(resultPointer);
        }
    }

    [TestMethod]
    public void NativeOpen_WithoutAnInfoBlock_ReturnsNoInput()
    {
        Assert.AreEqual(IntPtr.Zero,
            NativeTestHooks.NativeOpenMftDumpInputRaw(Encoding.UTF8.GetBytes(_path + '\0'), IntPtr.Zero));
    }

    [TestMethod]
    public void NativeOpen_WithoutAPath_FailsWithTheOpenError()
    {
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<MftDumpInputInfo>());
        try
        {
            Assert.AreEqual(IntPtr.Zero, NativeTestHooks.NativeOpenMftDumpInputRaw(null!, info));

            var opened = Marshal.PtrToStructure<MftDumpInputInfo>(info);
            Assert.StartsWith("Failed to open file. Error: ", opened.ErrorMessage);
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
    }

    [TestMethod]
    public void OpenInlineReader_WithoutAnInput_FailsWithTheInputError()
    {
        using var reader = MFTLibNative.OpenMftDumpInlineReader(new MftDumpInputHandle(), out var info);

        Assert.IsTrue(reader.IsInvalid);
        Assert.AreEqual("Dump input is invalid", info.ErrorMessage);
        Assert.AreEqual(0UL, info.TotalRecords);
    }

    [TestMethod]
    [DataRow(1, "Failed to allocate inline content reader")]
    [DataRow(NativeTestHooks.InlineReaderException, "Out of memory in native operation")]
    public void OpenInlineReader_ReaderAllocationFails_FailsWithTheAllocationError(int fault, string expected)
    {
        using var input = MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(_path), out _);
        NativeTestHooks.NativeSetAllocFailCountdown(fault);

        using var reader = MFTLibNative.OpenMftDumpInlineReader(input, out var info);

        Assert.IsTrue(reader.IsInvalid);
        Assert.AreEqual(expected, info.ErrorMessage);
    }

    [TestMethod]
    public void NativeClose_WithoutAnInput_DoesNothing()
    {
        MFTLibNative.CloseMftDumpInput(IntPtr.Zero);

        using var input = MftDumpInput.Open(_path);
        Assert.AreEqual(1024u, input.RecordSize);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "null input")]
    [DataRow(true, DisplayName = "null sink")]
    public void NativeStreamingParse_WithoutInputAndSink_ReturnsAnErrorResult(bool openInput)
    {
        var inputHandle = openInput
            ? MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(_path), out _)
            : new MftDumpInputHandle();
        using (inputHandle)
        {
            var resultPointer = NativeTestHooks.NativeParseMftDumpInputStreamingRaw(inputHandle.DangerousGetHandle(),
                4, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            try
            {
                var result = Marshal.PtrToStructure<MftParseResult>(resultPointer);
                Assert.AreEqual("Dump input or sink is invalid", result.ErrorMessage);
                Assert.AreEqual(0UL, result.UsedRecords);
            }
            finally
            {
                MFTLibNative.Hooks._freeMftResult(resultPointer);
            }
        }
    }

    [TestMethod]
    public void NativeOpenInlineReader_WithoutAnInfoBlock_ReturnsNoReader()
    {
        using var input = MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(_path), out _);

        Assert.AreEqual(IntPtr.Zero,
            NativeTestHooks.NativeOpenMftDumpInlineReaderRaw(input.DangerousGetHandle(), IntPtr.Zero));
        Assert.AreEqual(IntPtr.Zero, NativeTestHooks.NativeOpenMftInlineReaderRaw(IntPtr.Zero, IntPtr.Zero));
        NativeTestHooks.NativeReadMftInlineContentRaw(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        Assert.IsFalse(input.IsInvalid);
    }

    [TestMethod]
    public void NativeGenerateFixture_WithoutAPath_WritesNothing()
    {
        Assert.IsFalse(NativeTestHooks.NativeGenerateFixtureMftUtf8(null!));
    }

    [TestMethod]
    public unsafe void NativeParse_ZeroBufferSize_ReadsOneRecordPerChunk()
    {
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<MftDumpInputInfo>());
        var input = NativeTestHooks.NativeOpenMftDumpInputRaw(Encoding.UTF8.GetBytes(_path + '\0'), info);
        try
        {
            Assert.AreNotEqual(IntPtr.Zero, input);
            var opened = Marshal.PtrToStructure<MftDumpInputInfo>(info);
            Assert.AreEqual(16UL * 1024, opened.LengthBytes);
            Assert.AreEqual(1024u, opened.RecordSize);
            Assert.AreEqual(string.Empty, opened.ErrorMessage);

            var resultPointer = NativeTestHooks.NativeParseMftDumpInputRaw(input, 0, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero);
            try
            {
                var result = Marshal.PtrToStructure<MftParseResult>(resultPointer);
                Assert.AreEqual(string.Empty, result.ErrorMessage);
                Assert.AreEqual(7UL, result.UsedRecords);
                var chunkThreadCounts = stackalloc uint[32];
                Assert.AreEqual(16u, NativeTestHooks.NativeGetChunkThreadCounts(chunkThreadCounts, 32),
                    "a zero buffer is raised to one record, so each of the sixteen records is a chunk");
            }
            finally
            {
                MFTLibNative.Hooks._freeMftResult(resultPointer);
            }
        }
        finally
        {
            MFTLibNative.CloseMftDumpInput(input);
            Marshal.FreeHGlobal(info);
        }
    }
}
