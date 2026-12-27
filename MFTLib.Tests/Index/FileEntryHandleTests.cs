using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     <c>FileEntry.Open</c> returns a handle on a file or a directory and <c>OpenStream</c> a stream over a file,
///     for walked entries on every operating system.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileEntryHandleTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_AFileEntry_ReturnsAHandleTheCallerDisposes(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var entry = Find(index, Path.Combine(fixture.TreeRoot, "Documents", "readme.md"));

        var handle = entry.Open(FileAccess.Read, preserveLastAccess: preserve);
        using (handle)
        {
            Assert.IsFalse(handle.IsClosed);
            var buffer = new byte[16];
            Assert.AreEqual(5, RandomAccess.Read(handle, buffer, 0));
        }

        Assert.IsTrue(handle.IsClosed);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OpenStream_AFileEntry_ReadsTheFile(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var entry = Find(index, Path.Combine(fixture.TreeRoot, "Documents", "readme.md"));

        await using var stream = entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve);

        Assert.AreEqual(5, stream.Length);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_ADirectoryEntry_ReturnsAHandleOnTheDirectory(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents");
        var entry = Find(index, path);

        using var handle = entry.Open(FileAccess.Read, preserveLastAccess: preserve);

        Assert.IsTrue(File.GetAttributes(handle).HasFlag(FileAttributes.Directory));
        Assert.AreEqual(Directory.GetLastWriteTimeUtc(path), File.GetLastWriteTimeUtc(handle));
    }

    [TestMethod]
    public async Task Open_AFileEntryWhosePathIsNowADirectory_ReturnsAHandleOnIt()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var entry = Find(index, path);
        File.Delete(path);
        Directory.CreateDirectory(path);

        using var handle = entry.Open(FileAccess.Read);

        Assert.IsTrue(File.GetAttributes(handle).HasFlag(FileAttributes.Directory));
    }

    [TestMethod]
    public async Task Open_ADirectoryEntryThatWasDeleted_ThrowsFileNotFound()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents");
        var entry = Find(index, path);
        Directory.Delete(path, recursive: true);

        Assert.ThrowsExactly<FileNotFoundException>(() => entry.Open(FileAccess.Read).Dispose());
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(FileAccess.Write, FileOptions.None, "access")]
    [DataRow(FileAccess.ReadWrite, FileOptions.None, "access")]
    [DataRow(FileAccess.Read, FileOptions.DeleteOnClose, "options")]
    public async Task Open_ADirectoryInAWayPosixCannotHonor_IsRefused(FileAccess access, FileOptions options,
        string parameter)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents");
        var entry = Find(index, path);

        var failure = Assert.ThrowsExactly<ArgumentException>(() => entry.Open(access, options).Dispose());

        Assert.AreEqual(parameter, failure.ParamName);
        Assert.Contains(path, failure.Message);
        Assert.IsTrue(Directory.Exists(path));
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [UnsupportedOSPlatform("windows")]
    public async Task Open_ADirectoryOnPosix_ThrowsTheTypeOfTheFailure()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents");
        var entry = Find(index, path);
        var missing = new FileEntry.ByIdOpenMode(FileAccess.Read);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => entry.Open(default).Dispose());
        Assert.ThrowsExactly<FileNotFoundException>(
            () => DirectoryHandle.Open(Path.Combine(path, "absent"), missing).Dispose());
        Assert.ThrowsExactly<IOException>(
            () => DirectoryHandle.Open(Path.Combine(path, new string('a', 4096)), missing).Dispose());

        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            // A privileged process reads a directory whatever its mode says.
            if (!Environment.IsPrivilegedProcess)
            {
                Assert.ThrowsExactly<UnauthorizedAccessException>(() => entry.Open(FileAccess.Read).Dispose());
            }
        }
        finally
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    [TestMethod]
    public void SelectCloseOnExecFlag_ChoosesThePlatformValueAndRefusesOthers()
    {
        Assert.AreEqual(0x80000, Libc.SelectCloseOnExecFlag(OSPlatform.Linux));
        Assert.AreEqual(0x1000000, Libc.SelectCloseOnExecFlag(OSPlatform.OSX));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => Libc.SelectCloseOnExecFlag(OSPlatform.Windows));
    }

    Task<FileIndex> OpenAsync(IndexTreeFixture fixture) =>
        FileIndex.OpenAsync(fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), TestContext.CancellationToken);

    FileEntry Find(FileIndex index, string path) => index.Find(path, TestContext.CancellationToken)!.Value;
}
