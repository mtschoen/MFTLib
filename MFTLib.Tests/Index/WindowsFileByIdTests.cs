using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

[TestClass]
[DoNotParallelize]
public class WindowsFileByIdTests
{
    [TestCleanup]
    public void Cleanup()
    {
        Kernel32.Hooks.ResetToDefaults();
    }
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_RoundTripsARealFileThroughItsFileReference()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "round trip");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot), FileAccess.Read);
        using var reader = new StreamReader(stream);

        Assert.AreEqual("round trip", reader.ReadToEnd());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_WithWriteAccess_OpensAndAcceptsAWrite()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "before");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        using (var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot), FileAccess.Write))
        {
            stream.SetLength(0);
            using var writer = new StreamWriter(stream);
            writer.Write("after");
        }

        Assert.AreEqual("after", File.ReadAllText(path));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_WithReadWriteAccess_ReadsAndWritesThroughTheSameHandle()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "before");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot), FileAccess.ReadWrite);
        using var reader = new StreamReader(stream);
        Assert.AreEqual("before", reader.ReadToEnd());

        stream.SetLength(0);
        stream.Seek(0, SeekOrigin.Begin);
        using var writer = new StreamWriter(stream);
        writer.Write("after");
        writer.Flush();

        Assert.AreEqual(5, stream.Length);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_InvalidVolumeHintPath_ThrowsIOExceptionNamingThePath()
    {
        using var missingDirectory = new TempDirectory("mftlib-missing-hint", create: false);
        var missingPath = Path.Combine(missingDirectory.Path, "no-such-directory");

        var failedHandle = new SafeFileHandle(new IntPtr(-1), false);
        Kernel32.Hooks._createFile = (_, _, _, _, _, _, _) =>
        {
            Marshal.SetLastPInvokeError(3);
            return failedHandle;
        };

        var failure = Assert.ThrowsExactly<IOException>(
            () => ByIdOpens.Open(missingPath, recordNumber: 5, sequenceNumber: 1, expectedVolumeSerial: 1, FileAccess.Read));

        Assert.Contains(missingPath, failure.Message);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_UnrecognizedFileAccessValue_ThrowsArgumentOutOfRangeException()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "x");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot), default));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_ThrowsFileNotFoundExceptionNamingTheRecordWhenTheSequenceNumberIsWrong()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "x");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        var failure = Assert.ThrowsExactly<FileNotFoundException>(
            () => ByIdOpens.Open(volumeRoot, recordNumber, (ushort)(sequenceNumber + 1), RealSerial(volumeRoot), FileAccess.Read));

        Assert.Contains(recordNumber.ToString(CultureInfo.InvariantCulture), failure.Message);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_WhenTheOpenedHandleIsOnAnotherVolume_ThrowsIOExceptionAndClosesTheHandle()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "other volume");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;
        var realSerial = RealSerial(volumeRoot);
        SafeFileHandle? inspected = null;
        var serialReads = 0;
        Kernel32.Hooks._readVolumeSerialByHandle = (handle, out serial) =>
        {
            // The reference handle is read first and is on the scanned volume; the file's own handle is not.
            serial = ++serialReads == 1 ? realSerial : realSerial ^ (1UL << 63);
            inspected = handle;
            return true;
        };

        var failure = Assert.ThrowsExactly<IOException>(
            () => ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, realSerial, FileAccess.Read));

        Assert.Contains("expected serial", failure.Message);
        Assert.AreEqual(2, serialReads);
        Assert.IsNotNull(inspected);
        Assert.IsTrue(inspected.IsClosed, "the by-id handle must be closed when the serial differs");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_WhenTheBlockRecordsNoSerial_ThrowsIOException()
    {
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;

        var failure = Assert.ThrowsExactly<IOException>(
            () => ByIdOpens.Open(volumeRoot, 5, 1, expectedVolumeSerial: 0, FileAccess.Read));

        Assert.Contains("records no volume serial", failure.Message);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_WithNoBuffering_ReachesTheHandleAndAcceptsOnlyAlignedReads()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "unbuffered");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot),
            new FileEntry.ByIdOpenMode(FileAccess.Read, FileEntry.NoBuffering));

        using var aligned = AlignedBuffer.Allocate(4096);
        Assert.AreEqual("unbuffered".Length, stream.Read(aligned.Span));
        stream.Seek(0, SeekOrigin.Begin);
        Assert.ThrowsExactly<IOException>(() => stream.Read(aligned.Span[..1]),
            "a one-byte read is not sector-sized, so only a handle opened with FILE_FLAG_NO_BUFFERING refuses it");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_WithAsynchronous_ReturnsAnAsynchronousStreamOverAnOverlappedHandle()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "overlapped");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot),
            new FileEntry.ByIdOpenMode(FileAccess.Read, FileOptions.Asynchronous));

        Assert.IsTrue(stream.IsAsync);
        Assert.AreEqual("overlapped", new StreamReader(stream).ReadToEnd());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Open_WithoutAsynchronous_ReturnsASynchronousStream()
    {
        using var temporaryFile = new TempFile("mftlib-openbyid", create: false);
        var path = temporaryFile.Path;
        File.WriteAllText(path, "x");
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;

        using var stream = ByIdOpens.Open(volumeRoot, recordNumber, sequenceNumber, RealSerial(volumeRoot),
            new FileEntry.ByIdOpenMode(FileAccess.Read, FileOptions.SequentialScan));

        Assert.IsFalse(stream.IsAsync);
    }

    [TestMethod]
    public void BufferSizeFor_NoBuffering_IsZeroAndEveryOtherOptionKeepsTheDefault()
    {
        Assert.AreEqual(0, WindowsFileById.BufferSizeFor(FileEntry.NoBuffering));
        Assert.AreEqual(0, WindowsFileById.BufferSizeFor(FileEntry.NoBuffering | FileOptions.Asynchronous));
        Assert.AreEqual(4096, WindowsFileById.BufferSizeFor(FileOptions.None));
        Assert.AreEqual(4096, WindowsFileById.BufferSizeFor(FileOptions.Asynchronous | FileOptions.SequentialScan));
    }

    [SupportedOSPlatform("windows")]
    static ulong RealSerial(string volumeRoot) => PlatformVolumeFacts.ReadSerial(volumeRoot, "NTFS");
}

/// <summary>Native memory aligned to a sector boundary, the buffer shape an unbuffered read requires.</summary>
sealed unsafe class AlignedBuffer : IDisposable
{
    readonly void* _pointer;
    readonly int _length;

    AlignedBuffer(void* pointer, int length)
    {
        _pointer = pointer;
        _length = length;
    }

    public Span<byte> Span => new(_pointer, _length);

    public static AlignedBuffer Allocate(int length) =>
        new(NativeMemory.AlignedAlloc((nuint)length, 4096), length);

    public void Dispose() => NativeMemory.AlignedFree(_pointer);
}

/// <summary>
///     Reads the NTFS file reference (record number plus sequence number) an open handle names,
///     the same identity <see cref="WindowsFileById.Open" /> is given to reopen the file by id
///     instead of by path. Test-only: production code never needs to read this back, only to
///     pass it through from the index's own columns.
/// </summary>
[SupportedOSPlatform("windows")]
static class FileReferenceProbe
{
    const uint FileReadAttributes = 0x80;
    const uint ShareAll = 0x7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    const uint OpenExisting = 3;
    const uint BackupSemantics = 0x02000000; // FILE_FLAG_BACKUP_SEMANTICS, which opening a directory needs
    const uint OpenReparsePoint = 0x00200000; // FILE_FLAG_OPEN_REPARSE_POINT, which reads a junction itself

    public static (uint RecordNumber, ushort SequenceNumber) Read(string path, bool openLink = false)
    {
        using var handle = CreateFileW(path, FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting,
            openLink ? BackupSemantics | OpenReparsePoint : BackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new IOException($"Could not open '{path}' to read its file reference.",
                Marshal.GetHRForLastWin32Error());
        }

        if (!GetFileInformationByHandle(handle, out var information))
        {
            throw new IOException($"Could not read file information for '{path}'.",
                Marshal.GetHRForLastWin32Error());
        }

        var fileIndex = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
        return ((uint)(fileIndex & 0xFFFFFFFF), (ushort)(fileIndex >> 48));
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    // Mirrors the Win32 BY_HANDLE_FILE_INFORMATION layout. Pack = 4 and flat uint pairs for
    // each FILETIME member keep every field naturally aligned; declaring a FILETIME member as
    // a single 8-byte field instead would pull in 8-byte alignment and insert four bytes of
    // padding before it, shifting every field after and yielding a garbage file index.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
