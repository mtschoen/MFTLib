using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>
///     The exception types <c>FileEntry.Open</c> throws: a failed open by file id uses the same .NET types as a failed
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

    static void AssertBothThrow<TException>(FileEntry walked, FileEntry mft, FileAccess access, int expectedHResult)
        where TException : Exception
    {
        foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", mft) })
        {
            var failure = Failure(entry, access, preserve: false);

            Assert.AreEqual(typeof(TException), failure.GetType(), route);
            Assert.AreEqual(expectedHResult, failure.HResult, route);
        }
    }

    static Exception Failure(FileEntry entry, FileAccess access, bool preserve) =>
        Assert.Throws<Exception>(() => entry.Open(access, preserveLastAccess: preserve).Dispose());
}
