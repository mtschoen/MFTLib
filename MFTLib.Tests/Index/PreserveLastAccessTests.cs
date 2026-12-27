using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>
///     <c>FileEntry.Open(access, options, preserveLastAccess: true)</c>: the marked open leaves NTFS last access
///     alone by id and by path, falls back to the plain open on a refusal, and reports every plain-open error unchanged.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PreserveLastAccessTests
{
    const uint FileWriteAttributes = 0x100;
    static readonly DateTime BackdatedAccess = new(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup()
    {
        FileEntry.Dependencies.ResetToDefaults();
        Kernel32.Hooks.ResetToDefaults();
    }

    [TestMethod]
    public async Task Open_PreserveOnAWalkEntry_ReadsTheContentOnEveryPlatform()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var entry = index.Find(Path.Combine(fixture.TreeRoot, "Documents", "readme.md"), TestContext.CancellationToken)!.Value;

        await using var stream = entry.OpenStream(FileAccess.Read, preserveLastAccess: true);
        using var reader = new StreamReader(stream, leaveOpen: true);

        Assert.AreEqual("hello", await reader.ReadToEndAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Open_ByPath_PreserveKeepsLastAccessAndTheDefaultMovesIt()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var entry = index.Find(path, TestContext.CancellationToken)!.Value;

        await AssertPreserveContractAsync(entry, path);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Open_ById_PreserveKeepsLastAccessAndTheDefaultMovesIt()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-byid", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "preserve by id", TestContext.CancellationToken);
        await using var mftEntry = MftEntryFor(temporaryFile.Path);

        await AssertPreserveContractAsync(mftEntry.Entry, temporaryFile.Path);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Open_PreserveOnAReadOnlyFile_KeepsLastAccessByIdAndByPath()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-readonly", create: false);
        var path = temporaryFile.Path;
        await File.WriteAllTextAsync(path, "read only", TestContext.CancellationToken);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            File.SetLastAccessTimeUtc(path, BackdatedAccess);
            await using var mftEntry = MftEntryFor(path);
            await ReadAllAsync(mftEntry.Entry, FileAccess.Read, preserve: true);
            Assert.AreEqual(BackdatedAccess, File.GetLastAccessTimeUtc(path), "by id");

            await using (var stream = AsStream(LastAccessMarker.TryOpenByPath(path, FileAccess.Read, FileOptions.None)))
            {
                Assert.IsNotNull(stream, "a read-only file accepts the marked open");
                await stream.ReadExactlyAsync(new byte[4], TestContext.CancellationToken);
            }

            Assert.AreEqual(BackdatedAccess, File.GetLastAccessTimeUtc(path), "by path");
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OpenByPath_AMoreThanTwoHundredSixtyCharacterPath_OpensMarkedAndKeepsLastAccess()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-long", create: false);
        var deep = Path.GetDirectoryName(temporaryFile.Path)!;
        while (deep.Length < 300)
        {
            deep = Path.Combine(deep, new string('d', 50));
        }

        Directory.CreateDirectory(deep);
        var path = Path.Combine(deep, "long.bin");
        await File.WriteAllTextAsync(path, "long path", TestContext.CancellationToken);
        File.SetLastAccessTimeUtc(path, BackdatedAccess);

        await using (var stream = AsStream(LastAccessMarker.TryOpenByPath(path, FileAccess.Read, FileOptions.None)))
        {
            Assert.IsNotNull(stream);
            Assert.AreEqual("long path", await new StreamReader(stream).ReadToEndAsync(TestContext.CancellationToken));
        }

        Assert.IsGreaterThan(260, path.Length);
        Assert.AreEqual(BackdatedAccess, File.GetLastAccessTimeUtc(path));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Open_WithWriteAccess_PreserveKeepsLastAccessAndWritingStillChangesLastWrite()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-write", create: false);
        var path = temporaryFile.Path;
        await File.WriteAllTextAsync(path, "before", TestContext.CancellationToken);
        File.SetLastAccessTimeUtc(path, BackdatedAccess);
        File.SetLastWriteTimeUtc(path, BackdatedAccess);
        await using var mftEntry = MftEntryFor(path);

        await using (var stream = mftEntry.Entry.OpenStream(FileAccess.ReadWrite, preserveLastAccess: true))
        {
            await stream.ReadExactlyAsync(new byte[3], TestContext.CancellationToken);
            stream.Position = 0;
            await stream.WriteAsync("after!"u8.ToArray(), TestContext.CancellationToken);
        }

        Assert.AreEqual("after!", await File.ReadAllTextAsync(path, TestContext.CancellationToken));
        Assert.AreEqual(BackdatedAccess, File.GetLastAccessTimeUtc(path), "last access");
        Assert.AreNotEqual(BackdatedAccess, File.GetLastWriteTimeUtc(path), "last write still moves");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OpenById_WhenTheMarkedOpenIsRefused_ReturnsThePlainHandleOpenedFirst()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-refused", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "refused open", TestContext.CancellationToken);
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(temporaryFile.Path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(temporaryFile.Path))!;
        var realOpen = Kernel32.Hooks._openFileById;
        List<uint> requestedAccess = [];
        var markerCalls = 0;
        Kernel32.Hooks._markLastAccessUnchanged = _ =>
        {
            markerCalls++;
            return true;
        };
        Kernel32.Hooks._openFileById = (volume, fileId, access, flags) =>
        {
            requestedAccess.Add(access);
            return (access & FileWriteAttributes) != 0
                ? new SafeFileHandle(IntPtr.Zero, ownsHandle: false)
                : realOpen(volume, fileId, access, flags);
        };

        await using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot),
            new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: true));

        Assert.AreEqual("refused open", await new StreamReader(stream, leaveOpen: true).ReadToEndAsync(TestContext.CancellationToken));
        Assert.HasCount(2, requestedAccess);
        Assert.AreEqual(0u, requestedAccess[0] & FileWriteAttributes, "the first open asks for the plain access");
        Assert.AreEqual(requestedAccess[0] | FileWriteAttributes, requestedAccess[1], "the marked open adds the attribute-write right");
        Assert.AreEqual(0, markerCalls, "a refused open has no handle to mark");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OpenById_WhenTheMarkerIsRefused_ClosesTheMarkedHandleAndReturnsThePlainOne()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-marker-refused", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "refused marker", TestContext.CancellationToken);
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(temporaryFile.Path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(temporaryFile.Path))!;
        var realOpen = Kernel32.Hooks._openFileById;
        List<SafeFileHandle> handles = [];
        List<uint> requestedAccess = [];
        Kernel32.Hooks._markLastAccessUnchanged = _ => false;
        Kernel32.Hooks._openFileById = (volume, fileId, access, flags) =>
        {
            requestedAccess.Add(access);
            var handle = realOpen(volume, fileId, access, flags);
            handles.Add(handle);
            return handle;
        };

        await using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot),
            new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: true));

        Assert.AreEqual("refused marker", await new StreamReader(stream, leaveOpen: true).ReadToEndAsync(TestContext.CancellationToken));
        Assert.HasCount(2, handles);
        Assert.IsFalse(handles[0].IsClosed, "the plain handle is the one returned");
        Assert.IsTrue(handles[1].IsClosed, "the handle whose marker was refused is closed");
        Assert.AreEqual(requestedAccess[0] | FileWriteAttributes, requestedAccess[1]);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OpenById_WhenThePlainOpenIsRefused_MakesNoMarkedOpenAndReportsItsError()
    {
        const int errorAccessDenied = 5;
        using var temporaryFile = new TempFile("mftlib-preserve-denied", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "denied", TestContext.CancellationToken);
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(temporaryFile.Path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(temporaryFile.Path))!;
        List<uint> requestedAccess = [];
        Kernel32.Hooks._openFileById = (_, _, access, _) =>
        {
            requestedAccess.Add(access);
            Marshal.SetLastPInvokeError(errorAccessDenied);
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        };

        var failure = Assert.ThrowsExactly<UnauthorizedAccessException>(() => ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber,
            RealSerial(volumeRoot), new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: true)));

        Assert.AreEqual(unchecked((int)0x80070000) | errorAccessDenied, failure.HResult);
        Assert.HasCount(1, requestedAccess);
        Assert.AreEqual(0u, requestedAccess[0] & FileWriteAttributes);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OpenById_WhenTheMarkerIsAccepted_ClosesThePlainHandle()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-accepted", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "accepted", TestContext.CancellationToken);
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(temporaryFile.Path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(temporaryFile.Path))!;
        var realOpen = Kernel32.Hooks._openFileById;
        List<SafeFileHandle> handles = [];
        Kernel32.Hooks._openFileById = (volume, fileId, access, flags) =>
        {
            var handle = realOpen(volume, fileId, access, flags);
            handles.Add(handle);
            return handle;
        };

        await using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot),
            new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: true));

        Assert.HasCount(2, handles);
        Assert.IsTrue(handles[0].IsClosed, "the plain handle is closed");
        Assert.AreSame(handles[1], stream.SafeFileHandle);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OpenByPath_WhenTheMarkedOpenOrMarkerIsRefused_ReturnsNullSoThePlainOpenFollows()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-path-refused", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "x", TestContext.CancellationToken);
        var realCreate = Kernel32.Hooks._createFile;
        Kernel32.Hooks._createFile = (path, access, share, security, disposition, flags, template) =>
            (access & FileWriteAttributes) != 0
                ? new SafeFileHandle(IntPtr.Zero, ownsHandle: false)
                : realCreate(path, access, share, security, disposition, flags, template);
        Assert.IsNull(LastAccessMarker.TryOpenByPath(temporaryFile.Path, FileAccess.Read, FileOptions.None), "open refused");

        Kernel32.Hooks._createFile = realCreate;
        List<SafeFileHandle> handles = [];
        Kernel32.Hooks._createFile = (path, access, share, security, disposition, flags, template) =>
        {
            var handle = realCreate(path, access, share, security, disposition, flags, template);
            handles.Add(handle);
            return handle;
        };
        Kernel32.Hooks._markLastAccessUnchanged = _ => false;
        Assert.IsNull(LastAccessMarker.TryOpenByPath(temporaryFile.Path, FileAccess.Read, FileOptions.None), "marker refused");
        Assert.HasCount(1, handles);
        Assert.IsTrue(handles[0].IsClosed);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void OpenByPath_ALongUncPath_UsesTheExtendedUncNamespace()
    {
        var suffix = @"server\share\" + new string('d', 240) + @"\document.txt";
        string? openedPath = null;
        Kernel32.Hooks._createFile = (path, _, _, _, _, _, _) =>
        {
            openedPath = path;
            return new SafeFileHandle(IntPtr.Zero, ownsHandle: false);
        };

        using var stream = LastAccessMarker.TryOpenByPath(@"\\" + suffix, FileAccess.Read, FileOptions.None);

        Assert.IsNull(stream);
        Assert.AreEqual(@"\\?\UNC\" + suffix, openedPath);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OpenById_FailuresAreTheSameWithAndWithoutPreserve()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-errors", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "x", TestContext.CancellationToken);
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(temporaryFile.Path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(temporaryFile.Path))!;
        var serial = RealSerial(volumeRoot);
        var missingVolume = Path.Combine(volumeRoot, "mftlib-no-such-folder-" + Guid.NewGuid().ToString("N"));

        (string Name, Action<bool> Open)[] failures =
        [
            ("stale sequence", preserve => ByIdOpens.Open(volumeRoot, recordNumber, (ushort)(sequenceNumber + 1), serial, new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: preserve)).Dispose()),
            ("serial mismatch", preserve => ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, serial ^ 1, new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: preserve)).Dispose()),
            ("no recorded serial", preserve => ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, 0, new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: preserve)).Dispose()),
            ("missing volume path", preserve => ByIdOpens.Open(missingVolume, recordNumber, sequenceNumber, serial, new FileEntry.ByIdOpenMode(FileAccess.Read, PreserveLastAccess: preserve)).Dispose()),
        ];
        foreach (var (name, open) in failures)
        {
            var plain = Assert.Throws<IOException>(() => open(false), name);
            var preserved = Assert.Throws<IOException>(() => open(true), name);
            Assert.AreEqual(plain.GetType(), preserved.GetType(), name);
            Assert.AreEqual(plain.HResult, preserved.HResult, name);
            Assert.AreEqual(plain.Message, preserved.Message, name);
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, serial, new FileEntry.ByIdOpenMode((FileAccess)99, PreserveLastAccess: true)));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Open_ByPath_FailuresAreTheSameWithAndWithoutPreserve()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var entry = index.Find(path, TestContext.CancellationToken)!.Value;

        // Sharing violation: another handle denies sharing, so both opens fail with the same error.
        await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var plain = Assert.ThrowsExactly<IOException>(() => entry.OpenStream(FileAccess.Read));
            var preserved = Assert.ThrowsExactly<IOException>(() => entry.OpenStream(FileAccess.Read, preserveLastAccess: true));
            Assert.AreEqual(plain.HResult, preserved.HResult);
        }

        // Missing file: deleted after indexing.
        File.Delete(path);
        var missingPlain = Assert.Throws<IOException>(() => entry.OpenStream(FileAccess.Read));
        var missingPreserved = Assert.Throws<IOException>(() => entry.OpenStream(FileAccess.Read, preserveLastAccess: true));
        Assert.AreEqual(missingPlain.GetType(), missingPreserved.GetType());
        Assert.AreEqual(missingPlain.HResult, missingPreserved.HResult);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Open_WithoutPreserve_NeverReachesTheMarkerOrTheMarkedOpen()
    {
        using var temporaryFile = new TempFile("mftlib-preserve-off", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "off", TestContext.CancellationToken);
        await using var mftEntry = MftEntryFor(temporaryFile.Path);
        var realOpen = Kernel32.Hooks._openFileById;
        var attributeWriteOpens = 0;
        var markerCalls = 0;
        Kernel32.Hooks._markLastAccessUnchanged = _ =>
        {
            markerCalls++;
            return true;
        };
        Kernel32.Hooks._openFileById = (volume, fileId, access, flags) =>
        {
            if ((access & FileWriteAttributes) != 0)
            {
                attributeWriteOpens++;
            }

            return realOpen(volume, fileId, access, flags);
        };

        await using (mftEntry.Entry.OpenStream(FileAccess.Read))
        {
        }

        await using (mftEntry.Entry.OpenStream(FileAccess.Read, FileOptions.SequentialScan))
        {
        }

        Assert.AreEqual(0, attributeWriteOpens);
        Assert.AreEqual(0, markerCalls);
    }

    async Task AssertPreserveContractAsync(FileEntry entry, string path)
    {
        File.SetLastAccessTimeUtc(path, BackdatedAccess);
        await ReadAllAsync(entry, FileAccess.Read, preserve: true);
        Assert.AreEqual(BackdatedAccess, File.GetLastAccessTimeUtc(path), "A preserving read must not move last access.");

        File.SetLastAccessTimeUtc(path, BackdatedAccess);
        await ReadAllAsync(entry, FileAccess.Read, preserve: false);
        if (File.GetLastAccessTimeUtc(path) == BackdatedAccess)
        {
            Assert.Inconclusive("This host does not update NTFS last access (disablelastaccess), so the moving half cannot be shown.");
        }
    }

    async Task ReadAllAsync(FileEntry entry, FileAccess access, bool preserve)
    {
        await using var stream = preserve
            ? entry.OpenStream(access, preserveLastAccess: true)
            : entry.OpenStream(access);
        var buffer = new byte[64];
        while (await stream.ReadAsync(buffer, TestContext.CancellationToken) > 0)
        {
        }
    }

    [SupportedOSPlatform("windows")]
    static ulong RealSerial(string volumeRoot) => PlatformVolumeFacts.ReadSerial(volumeRoot, "NTFS");

    /// <summary>An MFT entry for <paramref name="path" />, backed by a block of its own, so the by-id route is real.</summary>
    [SupportedOSPlatform("windows")]
    static MftEntryScope MftEntryFor(string path) => new(path);

    static FileStream? AsStream(SafeFileHandle? handle) => handle is null ? null : new FileStream(handle, FileAccess.Read);
}
