using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>A symbolic link to a file opens as the link itself, by id and by path, and is never followed.</summary>
[TestClass]
[DoNotParallelize]
[TestCategory("OsSpecific")]
public sealed class FileEntrySymbolicLinkTests
{
    const string TargetText = "target bytes";

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task Open_AFileLink_BothRoutesOpenTheLinkItself(bool preserve, bool dangling)
    {
        using var fixture = new IndexTreeFixture();
        var (link, target) = CreateFileLink(fixture);
        if (dangling)
        {
            File.Delete(target);
        }

        await using var index = await OpenAsync(fixture);
        var walked = Find(index, link);
        await using var scope = new MftEntryScope(link, openLink: true);

        foreach (var (route, entry) in new[] { ("walked", walked), ("MFT", scope.Entry) })
        {
            using var handle = entry.Open(FileAccess.Read, preserveLastAccess: preserve);
            Assert.IsTrue(File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint), route);
            Assert.AreEqual(0, RandomAccess.GetLength(handle), route);

            await using var stream = entry.OpenStream(FileAccess.Read, preserveLastAccess: preserve);
            Assert.AreEqual(0, stream.Length, route);
            Assert.AreEqual(-1, stream.ReadByte(), route);
        }

        Assert.AreEqual(0, walked.Size);
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Open_AFileLinkOnPosix_IsRefusedAndNotFollowed(bool dangling)
    {
        using var fixture = new IndexTreeFixture();
        var (link, target) = CreateFileLink(fixture);
        if (dangling)
        {
            File.Delete(target);
        }

        await using var index = await OpenAsync(fixture);
        var entry = Find(index, link);

        var failure = Assert.ThrowsExactly<IOException>(() => entry.Open(FileAccess.Read).Dispose());
        Assert.Contains(link, failure.Message);
        Assert.ThrowsExactly<IOException>(() => entry.OpenStream(FileAccess.Read).Dispose());
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => entry.Open(default).Dispose());
    }

    static (string Link, string Target) CreateFileLink(IndexTreeFixture fixture)
    {
        var target = Path.Combine(fixture.TreeRoot, "target.txt");
        File.WriteAllText(target, TargetText);
        var link = Path.Combine(fixture.TreeRoot, "link.txt");
        File.CreateSymbolicLink(link, target);
        return (link, target);
    }

    Task<FileIndex> OpenAsync(IndexTreeFixture fixture) =>
        FileIndex.OpenAsync(fixture.Options(volumeSerial: TestVolumeSerial.GetNext()), TestContext.CancellationToken);

    FileEntry Find(FileIndex index, string path) => index.Find(path, TestContext.CancellationToken)!.Value;
}
