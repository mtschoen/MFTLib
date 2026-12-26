using System.ComponentModel;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     Covers usn_journal.cpp WITHOUT admin, by injecting synthetic IOCTL responses
///     and failures through the native test seams (SetUsnIoSuccess / SetUsnIoFailError
///     / SetUsnOverlappedAbort). The native code parses our buffers exactly as it would
///     real kernel output, so the success, record-parse, grow, error, and watch/cancel
///     paths are all exercised with no elevated volume handle.
///     These replace the old RequiresAdmin USN tests that opened the live C: volume.
///     The genuinely-live integration smoke lives in UsnJournalLiveTests (LiveVolume).
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Windows)]
[TestCategory("OsSpecific")]
[DoNotParallelize]
public partial class UsnJournalSyntheticTests
{
    // Win32 error constants (mirror the native error branches).
    // ReSharper disable InconsistentNaming -- Win32 error code naming convention
    const uint ERROR_HANDLE_EOF = 38;
    const uint ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178;
    const uint ERROR_JOURNAL_NOT_ACTIVE = 1179;
    const uint ERROR_JOURNAL_ENTRY_DELETED = 1181;
    // ReSharper restore InconsistentNaming

    static readonly UsnJournalCursor Cursor = new(0xABCD, 500);

    [TestCleanup]
    public void Cleanup()
    {
        NativeTestHooks.NativeResetTestState();
        MFTLibNative.Hooks.ResetToDefaults();
        FileUtilities.Hooks.ResetToDefaults();
        Kernel32.Hooks.ResetToDefaults();
        JournalQueryFake.Reset();
        QueuedUsnReads.Release();
    }

    static void UseFakeHandle()
    {
        FileUtilities.Hooks._getVolumeHandle = _ => FakeVolumeHandle.Create();
    }

    static void UseDiskSpace(ulong totalBytes, ulong callerTotalAllocationUnits = 1,
        ulong actualAvailableAllocationUnits = 1, ulong callerAvailableAllocationUnits = 1)
    {
        Kernel32.Hooks._getDiskSpaceInformation = (rootPath, out diskSpaceInformation) =>
        {
            Assert.AreEqual(@"C:\", rootPath);
            diskSpaceInformation = new DiskSpaceInformation
            {
                ActualTotalAllocationUnits = totalBytes,
                ActualAvailableAllocationUnits = actualAvailableAllocationUnits,
                CallerTotalAllocationUnits = callerTotalAllocationUnits,
                CallerAvailableAllocationUnits = callerAvailableAllocationUnits,
                SectorsPerAllocationUnit = 1,
                BytesPerSector = 1
            };
            return 0;
        };
    }

    // Queues a synthetic IOCTL success buffer; keeps it alive until cleanup.
    static void QueueSuccess(byte[] data) => QueuedUsnReads.Queue(data);

    static byte[] BuildZeroLengthRecordBuffer(long nextUsn)
    {
        var data = new byte[sizeof(long) + 64];
        BitConverter.GetBytes(nextUsn).CopyTo(data, 0);
        return data;
    }

    // --- QueryUsnJournal: the managed query path, scripted through JournalQueryFake ---

    [TestMethod]
    public void QueryUsnJournal_SyntheticSuccess_ReturnsCursor()
    {
        UseFakeHandle();
        JournalQueryFake.Serve(journalIdentifier: 0xABCD, nextUsn: 5000);
        using var volume = MftVolume.Open('C');
        var cursor = volume.Journal.QueryUsnJournalCursor();
        Assert.AreEqual(0xABCDUL, cursor.JournalIdentifier);
        Assert.AreEqual(5000L, cursor.NextUsn);
    }

    [TestMethod]
    [DataRow((int)ERROR_JOURNAL_NOT_ACTIVE)]
    [DataRow((int)ERROR_JOURNAL_DELETE_IN_PROGRESS)]
    [DataRow(5)] // ERROR_ACCESS_DENIED
    public void QueryUsnJournal_IoctlFails_ThrowsTheWin32Error(int win32Error)
    {
        UseFakeHandle();
        JournalQueryFake.Fail(win32Error);
        using var volume = MftVolume.Open('C');
        var journal = volume.Journal;
        var exception = Assert.ThrowsExactly<Win32Exception>(() =>
            journal.QueryUsnJournalCursor());
        Assert.AreEqual(win32Error, exception.NativeErrorCode);
    }

    [TestMethod]
    public void QueryUsnJournalSettings_SyntheticSuccess_ReturnsSizing()
    {
        UseFakeHandle();
        JournalQueryFake.Serve(maximumSize: 0x08000000, allocationDelta: 0x01000000);
        using var volume = MftVolume.Open('C');
        var settings = volume.Journal.QueryUsnJournalSettings();
        Assert.AreEqual(0x08000000L, settings.MaximumSize);
        Assert.AreEqual(0x01000000L, settings.AllocationDelta);
    }
}
