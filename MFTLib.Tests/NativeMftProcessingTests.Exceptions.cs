using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class NativeMftProcessingTests
{
    [TestMethod]
    public void GenerateBuffer_ThreadStartFailureReturnsFalse()
    {
        const int recordCount = 16;
        var buffer = new byte[recordCount * 1024];
        MFTLibNative.MftSyntheticNativeOptions options = default;
        NativeTestHooks.NativeSetMaxThreads(3);
        NativeTestHooks.NativeSetAllocFailCountdown(-2);

        var success = NativeTestHooks.NativeGenerateSyntheticMftBuffer(buffer, recordCount, 1024, in options);

        // The hook rejects the third thread start; a smaller host can finish without reaching it.
        Assert.AreEqual(NativeTestHooks.NativeGetNativeHardwareThreadCount() < 3, success);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    [DataRow(256u, DisplayName = "starting the writer fails")]
    [DataRow(1u, DisplayName = "starting generation fails while an earlier write is outstanding")]
    public void GenerateDump_ThreadStartExceptionReturnsFalseAndReleasesTheFile(uint recordsPerBuffer)
    {
        using var temporaryFile = new TempFile();
        var path = temporaryFile.Path;
        NativeTestHooks.NativeSetMaxThreads(2);
        NativeTestHooks.NativeSetAllocFailCountdown(-2);
        Assert.IsFalse(MFTLibNative.GenerateSyntheticMftSized(path, 1024, recordsPerBuffer, 1024));
        using (var partial = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var writtenRecords = NativeTestHooks.NativeGetNativeHardwareThreadCount() == 1
                ? 2 * recordsPerBuffer
                : recordsPerBuffer == 1 ? 1u : 0u;
            Assert.AreEqual(writtenRecords * 1024L, partial.Length);
        }
        NativeTestHooks.NativeResetTestState();
        NativeTestHooks.NativeSetMaxThreads(2);
        Assert.IsTrue(MFTLibNative.GenerateSyntheticMftSized(path, 1024, 256, 1024));
        using var input = MftDumpInput.Open(path);
        using var result = input.Parse();
        Assert.IsGreaterThan(0UL, result.UsedRecords);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    [DataRow(-1, "Out of memory in native operation")]
    [DataRow(-2, "Native exception in operation")]
    [DataRow(-4, "Native exception in operation")]
    [DataRow(-5, "Native exception in operation")]
    [TestCategory("Smoke")]
    public void ParseDump_ExceptionReturnsEmptyFailureAndNextParseSucceeds(int mode, string message)
    {
        using var temporaryFile = new TempFile();
        var path = temporaryFile.Path;
        NativeTestHooks.NativeSetMaxThreads(2);
        Assert.IsTrue(MFTLibNative.GenerateSyntheticMftSized(path, 1024, 256, 1024));
        using var input = MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(path), out var info);
        Assert.IsFalse(input.IsInvalid, info.ErrorMessage);
        NativeTestHooks.NativeSetAllocFailCountdown(mode);
        var pointer = MFTLibNative.ParseMftDumpInput(input, 256, IntPtr.Zero, default);
        Assert.AreNotEqual(IntPtr.Zero, pointer);
        try
        {
            var result = Marshal.PtrToStructure<MftParseResult>(pointer);
            Assert.AreEqual(message, result.ErrorMessage);
            Assert.AreEqual(0UL, result.UsedRecords);
            Assert.AreEqual(IntPtr.Zero, result.Entries);
            Assert.AreEqual(IntPtr.Zero, result.EntryStrings);
        }
        finally
        {
            MFTLibNative.Hooks._freeMftResult(pointer);
        }

        NativeTestHooks.NativeResetTestState();
        NativeTestHooks.NativeSetMaxThreads(2);
        pointer = MFTLibNative.ParseMftDumpInput(input, 256, IntPtr.Zero, default);
        Assert.AreNotEqual(IntPtr.Zero, pointer);
        try
        {
            var result = Marshal.PtrToStructure<MftParseResult>(pointer);
            Assert.AreEqual(string.Empty, result.ErrorMessage);
            Assert.IsGreaterThan(0UL, result.UsedRecords);
        }
        finally
        {
            MFTLibNative.Hooks._freeMftResult(pointer);
        }
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    [DataRow(1u)]
    [DataRow(2u)]
    public void ParseDump_ExceptionAfterCompletedChunkDiscardsPartialOutput(uint threads)
    {
        using var temporaryFile = new TempFile();
        var path = temporaryFile.Path;
        NativeTestHooks.NativeSetMaxThreads(threads);
        Assert.IsTrue(MFTLibNative.GenerateSyntheticMftSized(path, 1024, 256, 1024));
        using var input = MFTLibNative.OpenMftDumpInput(MFTLibNative.NullTerminatedUtf8(path), out var info);
        Assert.IsFalse(input.IsInvalid, info.ErrorMessage);
        using var registration = new NativeProgressRegistration(new SynchronousProgress<MftScanProgress>(
            sample =>
            {
                if (sample.RecordsScanned == 256)
                {
                    NativeTestHooks.NativeSetAllocFailCountdown(-1);
                }
            }));
        var pointer = MFTLibNative.ParseMftDumpInput(input, 256, IntPtr.Zero, registration.Callback);
        Assert.AreNotEqual(IntPtr.Zero, pointer);
        try
        {
            var result = Marshal.PtrToStructure<MftParseResult>(pointer);
            Assert.Contains("Out of memory", result.ErrorMessage);
            Assert.AreEqual(0UL, result.UsedRecords);
            Assert.AreEqual(IntPtr.Zero, result.Entries);
            Assert.AreEqual(IntPtr.Zero, result.EntryStrings);
        }
        finally
        {
            MFTLibNative.Hooks._freeMftResult(pointer);
        }

        NativeTestHooks.NativeResetTestState();
        using var managedInput = MftDumpInput.Open(path);
        using var ordinaryResult = managedInput.Parse();
        Assert.IsGreaterThan(0UL, ordinaryResult.UsedRecords);
        using var failingInput = MftDumpInput.Open(path);
        NativeTestHooks.NativeSetAllocFailCountdown(-1);
        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => failingInput.Parse().Dispose());
        Assert.Contains("Out of memory", failure.Message);
    }
}
