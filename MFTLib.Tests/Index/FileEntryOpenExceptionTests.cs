using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>
///     The exception types <c>FileEntry.Open</c> and <c>OpenStream</c> throw: a failed open by file id uses the same .NET types as a failed
///     open by path, so a consumer's catch blocks do not depend on which producer made the row.
/// </summary>
[TestClass]
[DoNotParallelize]
[OSCondition(OperatingSystems.Windows)]
[TestCategory("OsSpecific")]
[SupportedOSPlatform("windows")]
public sealed class FileEntryOpenExceptionTests
{
    const int AccessDenied = unchecked((int)0x80070005);
    const int FileMissing = unchecked((int)0x80070002);
    const int SharingViolation = unchecked((int)0x80070020);
    const int GeneralInputOutput = unchecked((int)0x80131620); // the IOException default, COR_E_IO

    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup() => Kernel32.Hooks.ResetToDefaults();

    [TestMethod]
    [DataRow(5, typeof(UnauthorizedAccessException), AccessDenied, DisplayName = "access denied")]
    [DataRow(2, typeof(FileNotFoundException), FileMissing, DisplayName = "file not found")]
    [DataRow(87, typeof(FileNotFoundException), FileMissing, DisplayName = "stale file reference")]
    [DataRow(32, typeof(IOException), SharingViolation, DisplayName = "sharing violation")]
    [DataRow(1006, typeof(IOException), unchecked((int)0x800703EE), DisplayName = "any other error")]
    public async Task OpenById_ThrowsTheTypeOfTheWin32Error(int error, Type expected, int expectedHResult)
    {
        using var temporaryFile = new TempFile("mftlib-open-errors", create: false);
        await File.WriteAllTextAsync(temporaryFile.Path, "x", TestContext.CancellationToken);
        await using var scope = new MftEntryScope(temporaryFile.Path);
        Kernel32.Hooks._openFileById = (_, _, _, _) =>
        {
            Marshal.SetLastPInvokeError(error);
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        };

        foreach (var preserve in new[] { false, true })
        {
            var failure = Failure(scope.Entry, FileAccess.Read, preserve);

            Assert.AreEqual(expected, failure.GetType());
            Assert.AreEqual(expectedHResult, failure.HResult);
            Assert.Contains($"Win32 error {error}", failure.Message);
        }
    }

    [TestMethod]
    public async Task Open_AWalkedAndAnMftEntry_ThrowTheSameTypeForTheSameFailure()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var walked = index.Find(path, TestContext.CancellationToken)!.Value;
        await using var scope = new MftEntryScope(path);

        // Denied: a read-only file refuses write access on both routes, with no access control list to restore.
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            AssertBothThrow<UnauthorizedAccessException>(walked, scope.Entry, FileAccess.Write, AccessDenied);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        // Locked: another handle shares nothing.
        await using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AssertBothThrow<IOException>(walked, scope.Entry, FileAccess.Read, SharingViolation);
        }

        // Missing: deleted after the scan.
        File.Delete(path);
        AssertBothThrow<FileNotFoundException>(walked, scope.Entry, FileAccess.Read, FileMissing);
    }

    [TestMethod]
    public async Task Open_AfterTheParentDirectoryIsDeleted_BothRoutesThrowFileNotFound()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var documents = Path.Combine(fixture.TreeRoot, "Documents");
        var path = Path.Combine(documents, "readme.md");
        var walked = index.Find(path, TestContext.CancellationToken)!.Value;
        await using var scope = new MftEntryScope(path);

        Directory.Delete(documents, recursive: true);
        AssertBothThrow<FileNotFoundException>(walked, scope.Entry, FileAccess.Read, FileMissing);
    }

    [TestMethod]
    public async Task OpenById_StaleIdRejectsAndClosesANonSymlinkFallback()
    {
        using var temporaryFile = new TempFile("mftlib-open-fallback");
        var path = temporaryFile.Path;
        await using var scope = new MftEntryScope(path);
        SafeFileHandle? fallback = null;
        Kernel32.Hooks._openFileById = (_, _, _, flags) =>
        {
            if ((flags & Kernel32.FileFlagOpenReparsePoint) != 0)
            {
                return fallback = File.OpenHandle(path);
            }

            Marshal.SetLastPInvokeError(87);
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        };

        try
        {
            var failure = Assert.ThrowsExactly<FileNotFoundException>(() => scope.Entry.Open(FileAccess.Read).Dispose());

            Assert.Contains("Win32 error 87", failure.Message);
            Assert.IsTrue(fallback?.IsClosed);
        }
        finally
        {
            fallback?.Dispose();
        }
    }

    [TestMethod]
    public async Task OpenStream_ClosesTheHandleWhenStreamConstructionFails()
    {
        using var temporaryFile = new TempFile("mftlib-open-stream-failure");
        var path = temporaryFile.Path;
        await using var scope = new MftEntryScope(path);
        SafeFileHandle? synchronous = null;
        Kernel32.Hooks._openFileById = (_, _, _, _) => synchronous = File.OpenHandle(path);

        try
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                scope.Entry.OpenStream(FileAccess.Read, FileOptions.Asynchronous).Dispose());
            Assert.IsTrue(synchronous?.IsClosed);
        }
        finally
        {
            synchronous?.Dispose();
        }
    }

    [TestMethod]
    public async Task OpenStream_ADirectoryEntry_BothRoutesThrowEntryIsDirectoryAndOpenNothing()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var path = Path.Combine(fixture.TreeRoot, "Documents");
        var walked = index.Find(path, TestContext.CancellationToken)!.Value;
        await using var scope = new MftEntryScope(path);
        var nativeOpens = 0;
        Kernel32.Hooks._openFileById = (_, _, _, _) =>
        {
            nativeOpens++;
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        };
        Kernel32.Hooks._createFile = (_, _, _, _, _, _, _) =>
        {
            nativeOpens++;
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        };

        foreach (var entry in new[] { walked, scope.Entry })
        {
            foreach (var preserve in new[] { false, true })
            {
                var failure = Assert.ThrowsExactly<EntryIsDirectoryException>(
                    () => entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve).Dispose());
                Assert.AreEqual(GeneralInputOutput, failure.HResult);
                Assert.Contains(entry.ToString(), failure.Message);
                Assert.IsNull(failure.InnerException, "refused before any open");
            }
        }

        Assert.AreEqual(0, nativeOpens);
    }

    [TestMethod]
    [DataRow(0x00000001, DisplayName = "lowest bit")]
    [DataRow(0x00200000, DisplayName = "FILE_FLAG_OPEN_REPARSE_POINT")]
    [DataRow(0x02000000, DisplayName = "FILE_FLAG_BACKUP_SEMANTICS")]
    public async Task Open_AnUndefinedOptionsBit_BothRoutesThrowArgumentOutOfRange(int bit)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var walked = index.Find(path, TestContext.CancellationToken)!.Value;
        await using var scope = new MftEntryScope(path);

        foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", scope.Entry) })
        {
            foreach (var preserve in new[] { false, true })
            {
                var failure = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
                    () => entry.OpenStream(FileAccess.Read, (FileOptions)bit, preserve).Dispose(), route);

                Assert.AreEqual("options", failure.ParamName, route);
            }
        }
    }

    [TestMethod]
    public async Task Open_EveryDefinedOption_PassesValidationOnBothRoutes()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await FileIndex.OpenAsync(
            fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), CancellationToken.None);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var walked = index.Find(path, TestContext.CancellationToken)!.Value;
        await using var scope = new MftEntryScope(path);
        // Both opens report a missing file, so an accepted value reaches its open and DeleteOnClose removes nothing:
        // the walked path is moved away, and the by-id call is answered by the hook.
        File.Move(path, path + ".moved");
        uint flags = 0;
        Kernel32.Hooks._openFileById = (_, _, _, requested) =>
        {
            flags = requested;
            Marshal.SetLastPInvokeError(2);
            return new SafeFileHandle(new IntPtr(-1), ownsHandle: true);
        };
        var defined = Enum.GetValues<FileOptions>().Append(FileEntry.NoBuffering).ToList();
        defined.Add(defined.Aggregate((all, next) => all | next));

        foreach (var options in defined)
        {
            foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", scope.Entry) })
            {
                Assert.ThrowsExactly<FileNotFoundException>(
                    () => entry.OpenStream(FileAccess.Read, options).Dispose(), $"{route} {options}");
            }

            Assert.AreEqual((uint)options, flags, $"the by-id call receives {options}");
        }
    }

    static void AssertBothThrow<TException>(FileEntry walked, FileEntry mft, FileAccess access, int expectedHResult)
        where TException : Exception
    {
        foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", mft) })
        {
            foreach (var preserve in new[] { false, true })
            {
                var failure = Failure(entry, access, preserve);

                Assert.AreEqual(typeof(TException), failure.GetType(), route);
                Assert.AreEqual(expectedHResult, failure.HResult, route);
            }
        }
    }

    static Exception Failure(FileEntry entry, FileAccess access, bool preserve) =>
        Assert.Throws<Exception>(() => entry.OpenStream(access, preserveLastAccess: preserve).Dispose());
}
