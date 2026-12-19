using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// What opening a reader on a volume reports when the volume reads fine but the reader itself cannot be built.
public sealed partial class InlineContentReaderStateTests
{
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
