using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>
///     The unelevated volume-root handle both index journal reads share, and what they do
///     when the volume refuses the IOCTL. The handle is a real unelevated one on C:, because
///     opening it is the part worth exercising for real; only the IOCTL is swapped out,
///     through <c>Kernel32.Hooks._deviceIoControl</c>, so a volume whose journal is healthy
///     can still stand in for one that is not.
/// </summary>
[TestClass]
[DoNotParallelize]
public class UsnJournalVolumeInteropTests
{
    const int ErrorJournalNotActive = 1179;

    [TestCleanup]
    public void Cleanup()
    {
        Kernel32.Hooks.ResetToDefaults();
    }

    /// <summary>Fails every IOCTL whose control code matches, and serves the rest a reply.</summary>
    [SupportedOSPlatform("windows")]
    static void FailIoControl(uint failingCode, int lastError, byte[]? otherwise = null)
    {
        bool Fake(SafeFileHandle device, uint ioControlCode, IntPtr inBuffer, uint inBufferSize,
            IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped)
        {
            if (ioControlCode == failingCode)
            {
                // The production code reads Marshal.GetLastWin32Error, which is the managed
                // P/Invoke error slot - a fake delegate has to set it explicitly.
                Marshal.SetLastPInvokeError(lastError);
                bytesReturned = 0;
                return false;
            }

            var reply = otherwise ?? [];
            Marshal.Copy(reply, 0, outBuffer, reply.Length);
            bytesReturned = (uint)reply.Length;
            return true;
        }

        Kernel32.Hooks._deviceIoControl = Fake;
    }

    /// <summary>Serves one <c>USN_JOURNAL_DATA_V0</c> buffer to every query.</summary>
    static void ServeJournalData(byte[] journalData)
    {
        bool Fake(SafeFileHandle device, uint ioControlCode, IntPtr inBuffer, uint inBufferSize,
            IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped)
        {
            Marshal.Copy(journalData, 0, outBuffer, journalData.Length);
            bytesReturned = (uint)journalData.Length;
            return true;
        }

        Kernel32.Hooks._deviceIoControl = Fake;
    }

    /// <summary>A <c>USN_JOURNAL_DATA_V0</c> buffer: seven 8-byte fields.</summary>
    static byte[] BuildJournalData(ulong journalIdentifier = 0xABCD, long firstUsn = 1_000, long nextUsn = 4_600,
        ulong maximumSize = 128UL * 1024 * 1024, ulong allocationDelta = 16UL * 1024 * 1024)
    {
        var data = new byte[7 * 8];
        BinaryPrimitives.WriteUInt64LittleEndian(data, journalIdentifier);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(8), firstUsn);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), nextUsn);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(40), maximumSize);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(48), allocationDelta);
        return data;
    }

    static SyntheticJournalWindow? ReadLive(VolumeKey volume) =>
        JournalCheckpointCheck.ReadLiveJournal(volume) is { } window
            ? new SyntheticJournalWindow(window.JournalIdentifier, window.FirstUsn,
                window.NextUsn, window.AllocationDelta, window.MaximumSize)
            : null;

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void SettingsQuery_MetadataIoctlFails_SurfacesTheWin32Error()
    {
        FailIoControl(UsnJournalVolumeInterop.FsctlQueryUsnJournal, ErrorJournalNotActive);

        var exception = Assert.ThrowsExactly<Win32Exception>(() => UsnJournalSettingsQuery.Query('C'));
        Assert.AreEqual(ErrorJournalNotActive, exception.NativeErrorCode);
    }

    [TestMethod]
    public void QueryJournalData_ReadsEveryFieldTheCheckpointCheckNeeds()
    {
        var expectedHandle = new SafeFileHandle(new IntPtr(1), false);
        var opened = false;
        Kernel32.Hooks._createFile = (path, access, share, security, disposition, flags, template) =>
        {
            Assert.AreEqual(@"C:\", path);
            Assert.AreEqual(0x80u, access);
            Assert.AreEqual(7u, share);
            Assert.AreEqual(3u, disposition);
            Assert.AreEqual(0x02000000u, flags);
            Assert.AreEqual(IntPtr.Zero, security);
            Assert.AreEqual(IntPtr.Zero, template);
            opened = true;
            return expectedHandle;
        };
        ServeJournalData(BuildJournalData(journalIdentifier: 0xFEED, firstUsn: 2_048, nextUsn: 9_216));
        using var handle = UsnJournalVolumeInterop.OpenVolumeRoot('C', "read its journal for a test");
        Assert.IsTrue(opened);
        Assert.AreSame(expectedHandle, handle);
        var journal = UsnJournalVolumeInterop.QueryJournalData(handle);
        Assert.AreEqual(0xFEEDul, journal.UsnJournalIdentifier);
        Assert.AreEqual(2_048L, journal.FirstUsn);
        Assert.AreEqual(9_216L, journal.NextUsn);
        Assert.AreEqual(128UL * 1024 * 1024, journal.MaximumSize);
        Assert.AreEqual(16UL * 1024 * 1024, journal.AllocationDelta);
    }

    /// <summary>
    ///     A volume that refuses the journal query is not evidence that a cached checkpoint is
    ///     unusable, so the check reports nothing rather than forcing a rescan over it.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void CheckpointCheck_JournalQueryRefused_ReportsNothing()
    {
        FailIoControl(UsnJournalVolumeInterop.FsctlQueryUsnJournal, ErrorJournalNotActive);
        using var live = JournalIsolation.OverrideJournalWindow(ReadLive);

        Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(0xABCD, 10),
            JournalCheckpointLossDetection.RootOpening));
    }

    /// <summary>
    ///     A volume root that cannot be opened (a letter no volume is mounted on) is not evidence
    ///     that a cached checkpoint is unusable either: the live read reports nothing. Off Windows
    ///     there is no volume root to open at all, and the live read reports nothing there too.
    /// </summary>
    [TestMethod]
    public void ReadLiveJournal_VolumeRootWillNotOpen_ReportsNothing()
    {
        var mounted = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var unmounted = Enumerable.Range('D', 'Z' - 'D' + 1).Select(letter => (char)letter)
            .First(letter => !mounted.Contains(letter));

        Assert.IsNull(JournalCheckpointCheck.ReadLiveJournal(unmounted));
    }

    /// <summary>A host that is not Windows has no volume root to read, so the live read reports nothing.</summary>
    [TestMethod]
    public void ReadLiveJournal_HostIsNotWindows_ReportsNothing()
    {
        Assert.IsNull(JournalCheckpointCheck.ReadLiveJournal('C', isWindows: false));
    }

    /// <summary>
    ///     The check against a real volume, through the real unelevated handle. C:'s journal
    ///     id is never zero, so a checkpoint claiming journal 0 is always a recreated journal.
    ///     The test process forbids live journal reads, so this opts back in explicitly: it is
    ///     the one test whose subject is a real volume.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void CheckpointCheck_AgainstTheRealVolume_ReadsItsLiveJournal()
    {
        using var live = JournalIsolation.OverrideJournalWindow(ReadLive);
        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(0, 0),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNotNull(loss);
        Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, loss.Cause);
        Assert.AreEqual('C', loss.Volume);
        Assert.IsGreaterThanOrEqualTo(loss.FirstUsn, loss.NextUsn, "the journal window should not run backwards");
        Assert.IsGreaterThan(0, loss.JournalSettings.AllocationDelta);
        Assert.IsGreaterThan(0, loss.JournalSettings.MaximumSize);
        Assert.IsNull(loss.SizeThatWouldHaveRetained,
            "different journal instances have no comparable span for the size arithmetic");
        Assert.IsNull(loss.BytesBehind);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void CheckpointCheck_WithoutJournalIsolation_ReportsRecreatedJournal()
    {
        Kernel32.Hooks._createFile = (_, _, _, _, _, _, _) => new SafeFileHandle(new IntPtr(1), ownsHandle: false);
        ServeJournalData(BuildJournalData(journalIdentifier: 0xFEED, firstUsn: 2_048, nextUsn: 9_216));

        var window = JournalCheckpointCheck.ReadJournal('C', new JournalCheckpointCheck.JournalHooks());

        Assert.IsNotNull(window);
        using var observed = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(
            window.Value.JournalIdentifier, window.Value.FirstUsn, window.Value.NextUsn,
            window.Value.AllocationDelta, window.Value.MaximumSize));
        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(0, 0),
            JournalCheckpointLossDetection.RootOpening);
        Assert.IsNotNull(loss);
        Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, loss.Cause);
        Assert.AreEqual(2_048L, loss.FirstUsn);
        Assert.AreEqual(9_216L, loss.NextUsn);
    }

    /// <summary>
    ///     The guard the test process installs: without an override, no real volume is read,
    ///     so a warm start over a drive letter that happens to exist decides the same way as
    ///     one over a letter that does not.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void LiveJournalReadsAreForbiddenInThisTestProcess()
    {
        // C: really does have a journal, and really would answer, yet the check says nothing.
        Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(0, 0),
            JournalCheckpointLossDetection.RootOpening));

        // The real read is still reachable for a test that asks for it.
        using var live = JournalIsolation.OverrideJournalWindow(ReadLive);
        Assert.IsNotNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(0, 0),
            JournalCheckpointLossDetection.RootOpening));
    }

    /// <summary>
    ///     Automatic checks honor the process guard; explicit reads can still obtain
    ///     a journal window and supply it through an owned observation scope.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void CheckpointCheck_GuardedAndExplicitReads_UseTheSameJournalWindow()
    {
        var openedVolumes = 0;
        Kernel32.Hooks._createFile = (path, _, _, _, _, _, _) =>
        {
            Assert.AreEqual(@"C:\", path);
            openedVolumes++;
            return new SafeFileHandle(new IntPtr(1), ownsHandle: false);
        };
        ServeJournalData(BuildJournalData(
            journalIdentifier: 0xFEED, firstUsn: 2_048, nextUsn: 9_216));

        JournalCheckpointLoss? Check() => JournalCheckpointCheck.Check(
            'C', checkpoint: new UsnJournalCursor(0, 0),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNull(Check());
        Assert.AreEqual(0, openedVolumes, "guarded checks must not open a volume");

        var window = ReadLive('C');
        Assert.IsNotNull(window);
        Assert.AreEqual(new SyntheticJournalWindow(
            0xFEED, 2_048, 9_216, 16L * 1024 * 1024, 128L * 1024 * 1024), window.Value);
        Assert.AreEqual(1, openedVolumes);

        using (JournalIsolation.OverrideJournalWindow(ReadLive))
        {
            var loss = Check();
            Assert.IsNotNull(loss);
            Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, loss.Cause);
            Assert.AreEqual(2_048L, loss.FirstUsn);
            Assert.AreEqual(9_216L, loss.NextUsn);
            Assert.AreEqual(16L * 1024 * 1024, loss.JournalSettings.AllocationDelta);
            Assert.AreEqual(128L * 1024 * 1024, loss.JournalSettings.MaximumSize);
            Assert.AreEqual(2, openedVolumes);
        }

        using (JournalIsolation.OverrideJournalWindow(_ => null))
        {
            Assert.IsNull(Check());
            Assert.AreEqual(2, openedVolumes, "unknown overrides must not fall back to live reads");
        }

        Assert.IsNull(Check());
        Assert.AreEqual(2, openedVolumes, "scope disposal must preserve the process guard");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void ResetToDefaults_RestoresTheRealIoctl()
    {
        FailIoControl(UsnJournalVolumeInterop.FsctlQueryUsnJournal, ErrorJournalNotActive);
        Kernel32.Hooks.ResetToDefaults();

        // Back on the real IOCTL, C: answers its settings again.
        Assert.IsGreaterThan(0, UsnJournalSettingsQuery.Query('C').MaximumSize);
    }
}
