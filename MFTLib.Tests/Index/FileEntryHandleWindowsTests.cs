using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>Handles on directories, junctions and deleted records on Windows, by file id and by path.</summary>
[TestClass]
[DoNotParallelize]
[OSCondition(OperatingSystems.Windows)]
[TestCategory("OsSpecific")]
[SupportedOSPlatform("windows")]
public sealed class FileEntryHandleWindowsTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => Kernel32.Hooks.ResetToDefaults();

    [TestMethod]
    [DataRow(FileAccess.Read, false)]
    [DataRow(FileAccess.Read, true)]
    [DataRow(FileAccess.Write, false)]
    [DataRow(FileAccess.ReadWrite, true)]
    public async Task Open_ADirectoryEntry_BothRoutesReturnAHandleOnIt(FileAccess access, bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents");
        var walked = Find(index, path);
        await using var scope = new MftEntryScope(path);

        foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", scope.Entry) })
        {
            using var handle = entry.Open(access, preserveLastAccess: preserve);

            Assert.IsFalse(handle.IsInvalid, route);
            Assert.EndsWith(@"\Documents", HandleBoundFile.FinalPathOf(handle), route);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_AFileEntry_BothRoutesReturnAReadableHandle(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var walked = Find(index, path);
        await using var scope = new MftEntryScope(path);

        foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", scope.Entry) })
        {
            using var handle = entry.Open(FileAccess.Read, preserveLastAccess: preserve);
            Assert.AreEqual(5, RandomAccess.GetLength(handle), route);
            await using var stream = entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve);
            Assert.AreEqual(5, stream.Length, route);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_AJunctionEntry_BothRoutesOpenTheJunctionItself(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        var target = Path.Combine(fixture.TreeRoot, "Documents");
        var junction = Path.Combine(fixture.TreeRoot, "junction");
        FileIndexRootResolutionTests.CreateLink(junction, target);
        try
        {
            await using var index = await OpenAsync(fixture);
            var walked = Find(index, junction);
            await using var scope = new MftEntryScope(junction, openLink: true);

            foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", scope.Entry) })
            {
                using var handle = entry.Open(FileAccess.Read, preserveLastAccess: preserve);

                Assert.IsTrue(File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint), route);
            }
        }
        finally
        {
            Directory.Delete(junction);
        }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Open_ADeletedRecordAnotherHandleStillHolds_ThrowsFileNotFound(bool directory, bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        var path = Path.Combine(fixture.TreeRoot, "held");
        if (directory)
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            await File.WriteAllTextAsync(path, "held", TestContext.CancellationToken);
        }

        await using var scope = new MftEntryScope(path);
        // POSIX delete removes the name at once; the record stays, and opens by id, while this handle is open.
        using var holder = scope.Entry.Open(FileAccess.Read);
        if (directory)
        {
            Directory.Delete(path);
        }
        else
        {
            File.Delete(path);
        }

        Assert.IsFalse(Path.Exists(path));
        var failure = Assert.ThrowsExactly<FileNotFoundException>(
            () => scope.Entry.Open(FileAccess.Read, preserveLastAccess: preserve).Dispose());
        Assert.Contains("waits for its last handle to close", failure.Message);
        if (!directory)
        {
            Assert.ThrowsExactly<FileNotFoundException>(
                () => scope.Entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve).Dispose());
        }
    }

    [TestMethod]
    [DataRow(5, typeof(UnauthorizedAccessException))]
    [DataRow(3, typeof(FileNotFoundException))]
    [DataRow(32, typeof(IOException))]
    public async Task Open_AWalkedDirectoryTheSystemRefuses_ThrowsTheTypeOfTheError(int error, Type expected)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var entry = Find(index, Path.Combine(fixture.TreeRoot, "Documents"));
        Kernel32.Hooks._createFile = (_, _, _, _, _, _, _) =>
        {
            Marshal.SetLastPInvokeError(error);
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        };

        foreach (var preserve in new[] { false, true })
        {
            var failure = Assert.Throws<Exception>(
                () => entry.Open(FileAccess.Read, preserveLastAccess: preserve).Dispose());

            Assert.AreEqual(expected, failure.GetType());
        }
    }

    [TestMethod]
    public async Task Open_AWalkedDirectoryThatRefusesTheMarker_OpensPlainly()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var entry = Find(index, Path.Combine(fixture.TreeRoot, "Documents"));
        Kernel32.Hooks._markLastAccessUnchanged = _ => false;

        using var handle = entry.Open(FileAccess.Read, preserveLastAccess: true);

        Assert.IsFalse(handle.IsInvalid);
    }

    Task<FileIndex> OpenAsync(IndexTreeFixture fixture) =>
        FileIndex.OpenAsync(fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), TestContext.CancellationToken);

    FileEntry Find(FileIndex index, string path) => index.Find(path, TestContext.CancellationToken)!.Value;
}
