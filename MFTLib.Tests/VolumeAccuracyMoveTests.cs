using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;
using VolumeAccuracy;

namespace MFTLib.Tests;

// A directory renamed between the scan and the walk, on a real NTFS directory. Every time in the tree is backdated
// (change time included, which only the Win32 call can set), and the run's start lies after it, so the rename is the
// only thing the file system records as having happened during the run.
[TestClass]
[DoNotParallelize]
[OSCondition(OperatingSystems.Windows)] // change times and their backdating are NTFS behaviour
[TestCategory("OsSpecific")]
public sealed partial class VolumeAccuracyMoveTests : IDisposable
{
    static readonly DateTime Backdate = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    static readonly DateTimeOffset ScanStart = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    readonly TempDirectory _volume = new("mftlib-accuracy-move");

    public TestContext TestContext { get; set; } = null!;

    public void Dispose() => _volume.Dispose();

    string At(params string[] segments) => Path.Combine([_volume.Path, .. segments]);

    static SyntheticRow[] RowsBeforeTheMove() =>
    [
        new(5, ".", 5) { IsDirectory = true },
        new(20, "outer", 5) { IsDirectory = true },
        new(21, "old", 20) { IsDirectory = true },
        new(22, "deep", 21) { IsDirectory = true },
        new(23, "deeper", 22) { IsDirectory = true },
        new(24, "file.md", 23) { Size = 4 }
    ];

    [TestMethod]
    public async Task Accuracy_ADirectoryRenamedAfterTheScan_ExplainsItsWholeSubtree()
    {
        WriteBackdatedTree();

        var (exitCode, output) = await RunAsync(() => Directory.Move(At("outer", "old"), At("outer", "new")));

        Assert.AreEqual(0, exitCode, output);
        Assert.Contains($"{"moved-after-scan",-30} {2,12}  explained", output);
        Assert.Contains($"    {At("outer", "new", "deep", "deeper", "file.md")}: {At("outer", "new")} timestamps consistent with a move (observed ", output);
        Assert.Contains($"    {At("outer", "new", "deep")}: its directory {At("outer", "new")} changed at ", output);
    }

    [TestMethod]
    public async Task Accuracy_AMissedFileUnderADirectoryThatOnlyGainedAChild_StaysUnexplained()
    {
        WriteBackdatedTree();

        var (exitCode, output) = await RunAsync(() => File.WriteAllBytes(At("outer", "added.txt"), new byte[1]),
            RowsBeforeTheMove()[..^1]);

        Assert.AreEqual(SampleHost.UnexplainedDifferencesExitCode, exitCode, output);
        Assert.Contains($"{"walk-only",-30} {1,12}  UNEXPLAINED", output);
    }

    void WriteBackdatedTree()
    {
        var deeper = Directory.CreateDirectory(At("outer", "old", "deep", "deeper")).FullName;
        File.WriteAllBytes(Path.Combine(deeper, "file.md"), new byte[4]);
        foreach (var path in new[]
                 {
                     Path.Combine(deeper, "file.md"), deeper, At("outer", "old", "deep"), At("outer", "old"), At("outer")
                 })
        {
            SetAllTimes(path, Backdate);
        }
    }

    async Task<(int ExitCode, string Output)> RunAsync(Action duringTheScan, SyntheticRow[]? rows = null)
    {
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _volume.Path, new FakeTimeProvider(ScanStart),
            prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), _volume.Path, 4242).Apply(options));
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
        {
            duringTheScan();
            return rows ?? RowsBeforeTheMove();
        }));
        var exitCode = await host.RunSourceAsync(parsed!, source, new VolumeKey('C'), TestContext.CancellationToken);
        return (exitCode, output.ToString());
    }

    static void SetAllTimes(string path, DateTime time)
    {
        const uint writeAttributes = 0x100;
        const uint shareEverything = 0x7;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var handle = CreateFile(path, writeAttributes, shareEverything, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        Assert.IsFalse(handle.IsInvalid, $"cannot open {path}");
        var fileTime = time.ToFileTimeUtc();
        var information = new FileBasicInformation { _creationTime = fileTime, _lastWriteTime = fileTime, _changeTime = fileTime };
        Assert.IsTrue(SetFileInformationByHandle(handle, 0, in information, (uint)Marshal.SizeOf<FileBasicInformation>()));
    }

    // FILE_BASIC_INFO; a zero time or attribute word leaves that value as it is.
    [StructLayout(LayoutKind.Sequential)]
    struct FileBasicInformation
    {
        internal long _creationTime;
        internal long _lastAccessTime;
        internal long _lastWriteTime;
        internal long _changeTime;
        internal uint _attributes;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, in FileBasicInformation information,
        uint bufferSize);
}
