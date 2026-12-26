using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// What opening a reader on a volume reports: the records the $MFT's valid data holds, or the failure when the volume
// reads fine but the reader itself cannot be built.
public sealed partial class InlineContentReaderStateTests
{
    [TestMethod]
    public void OpenVolumeReader_AllocatedRecordsPastTheValidData_AreNotRecords()
    {
        using var volume = NativeTestHooks.OpenMemoryVolume(NativeMftProcessingTests.BuildEightFileImage(4 * 1024));
        using var reader = NativeMftRecordReader.Open(volume.Handle);
        var outcomes = new InlineContentOutcome[2];

        reader.ReadContent([new MftRecordReadRequest(3, 1), new MftRecordReadRequest(4, 1)],
            (requestIndex, outcome, _) => outcomes[requestIndex] = outcome, CancellationToken.None);

        Assert.AreEqual(4UL, reader.TotalRecords);
        Assert.AreSequenceEqual([InlineContentOutcome.Returned, InlineContentOutcome.Superseded], outcomes);
    }

    [TestMethod]
    [DataRow(1, "Failed to allocate inline content reader")]
    [DataRow(NativeTestHooks.InlineReaderException, "Out of memory in native operation")]
    public void OpenVolumeReader_ReaderAllocationFails_FailsWithTheAllocationErrorAndNoReader(int fault, string expected)
    {
        using var volume = NativeTestHooks.OpenMemoryVolume(SyntheticNtfsImage.Build(64));
        NativeTestHooks.NativeSetAllocFailCountdown(fault);

        using var failed = MFTLibNative.OpenMftInlineReader(volume.Handle, out var failure);

        Assert.IsTrue(failed.IsInvalid);
        Assert.AreEqual(expected, failure.ErrorMessage);
        Assert.AreEqual(0UL, failure.TotalRecords);
    }
}
