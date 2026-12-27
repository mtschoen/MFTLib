using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     What <c>FileEntry.Open</c> and <c>OpenStream</c> throw for a walked entry on every operating system, where .NET's own open by path
///     would throw another type than the by-id route does.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileEntryOpenWalkedTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OpenStream_ADirectoryEntry_ThrowsEntryIsDirectory(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var entry = Find(index, Path.Combine(fixture.TreeRoot, "Documents"));

        var failure = Assert.ThrowsExactly<EntryIsDirectoryException>(
            () => entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve).Dispose());

        Assert.IsInstanceOfType<IOException>(failure);
        Assert.Contains(entry.ToString(), failure.Message);
        Assert.IsNull(failure.InnerException, "refused before any open");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OpenStream_AFileEntryWhosePathIsNowADirectory_ThrowsEntryIsDirectory(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var path = Path.Combine(fixture.TreeRoot, "Documents", "readme.md");
        var entry = Find(index, path);
        File.Delete(path);
        Directory.CreateDirectory(path);

        var failure = Assert.ThrowsExactly<EntryIsDirectoryException>(
            () => entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve).Dispose());

        Assert.IsInstanceOfType<UnauthorizedAccessException>(failure.InnerException);
        Assert.Contains(entry.ToString(), failure.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_AfterTheParentDirectoryIsDeleted_ThrowsFileNotFound(bool preserve)
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var documents = Path.Combine(fixture.TreeRoot, "Documents");
        var path = Path.Combine(documents, "readme.md");
        var entry = Find(index, path);
        Directory.Delete(documents, recursive: true);

        var failure = Assert.ThrowsExactly<FileNotFoundException>(
            () => entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve).Dispose());

        Assert.IsInstanceOfType<DirectoryNotFoundException>(failure.InnerException);
        Assert.Contains(path, failure.Message);
    }

    [TestMethod]
    public async Task Open_AnUndefinedOptionsBit_ThrowsArgumentOutOfRange()
    {
        using var fixture = new IndexTreeFixture();
        await using var index = await OpenAsync(fixture);
        var entry = Find(index, Path.Combine(fixture.TreeRoot, "Documents", "readme.md"));

        var failure = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => entry.OpenStream(FileAccess.Read, (FileOptions)1).Dispose());

        Assert.AreEqual("options", failure.ParamName);
    }

    Task<FileIndex> OpenAsync(IndexTreeFixture fixture) =>
        FileIndex.OpenAsync(fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), TestContext.CancellationToken);

    FileEntry Find(FileIndex index, string path) => index.Find(path, TestContext.CancellationToken)!.Value;
}
