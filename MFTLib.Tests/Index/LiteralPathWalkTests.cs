using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Walks that must take a path literally: a root only a device path names, whose prefix is part of the path, and pruned
///     paths next to siblings that Windows normalization would confuse with them.
/// </summary>
[TestClass]
public sealed partial class LiteralPathWalkTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    static FileIndexOptions Options(string root) => new()
    {
        Root = RootKey.FromDirectory(root),
        Producer = ProducerSelection.WalkOnly,
        CacheMode = CacheMode.Disabled,
        BlockStore = MemoryBlockDirectory.Anonymous
    };

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(true, DisplayName = "Volume GUID")]
    [DataRow(false, DisplayName = "Device")]
    public async Task DevicePathRootWithoutAFinalPath_KeepsItsPrefixInPathOpenAndFind(bool isVolumeGuid)
    {
        using var tree = new LiteralFolderTree("normal");
        var drive = Path.GetPathRoot(tree.Parent)!;
        var device = isVolumeGuid ? VolumeGuidPath(drive) : @"\\?\GLOBALROOT\??\" + drive;
        var root = device + tree.Rendered("normal")[drive.Length..];
        var file = root + @"\" + LiteralFolderTree.FileName;
        var directories = new List<string?>();
        var options = Options(root) with
        {
            FinalPath = _ => new FinalPathResolution(null, "the volume has no DOS name"),
            ScanProgress = new SynchronousProgress<IndexScanProgress>(sample => directories.Add(sample.CurrentDirectory))
        };

        await using var index = await FileIndex.OpenAsync(options, Token);

        Assert.AreEqual(root, index.RootEntry(Token).Path);
        var entry = index.Search(new SearchQuery(null) { IsDirectory = false }, Token).Single();
        Assert.AreEqual(file, entry.Path);
        Assert.AreEqual(entry, index.Find(file, Token));
        Assert.Contains(root, directories);
        using var reader = new StreamReader(entry.Open(FileAccess.Read));
        Assert.AreEqual("normal", await reader.ReadToEndAsync(Token));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task Progress_NamesTheCurrentDirectoryAsEntriesRenderIt()
    {
        using var tree = new LiteralFolderTree("dir ", @"dir \sub");
        var directories = new List<string>();
        var options = Options(tree.Extended("dir ")) with
        {
            ScanProgress = new SynchronousProgress<IndexScanProgress>(sample =>
            {
                if (sample.CurrentDirectory is { } directory)
                {
                    directories.Add(directory);
                }
            })
        };

        await using var index = await FileIndex.OpenAsync(options, Token);

        Assert.AreSequenceEqual([tree.Rendered("dir "), tree.Rendered(@"dir \sub")], directories);
    }

    // Each folder is pruned by its own name only. The files listed under a sibling show whether the walk entered it.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow("dir ", true)]
    [DataRow("dir ", false)]
    [DataRow("dir.", true)]
    [DataRow("dir.", false)]
    [DataRow("dir", true)]
    [DataRow("dir", false)]
    public async Task PrunedPath_PrunesOnlyTheFolderItSpells(string pruned, bool isExtended)
    {
        string[] folders = ["dir", "dir ", "dir."];
        using var tree = new LiteralFolderTree(folders);
        var options = Options(tree.Parent) with
        {
            DirectoryWalk = new DirectoryWalkOptions
            {
                PrunedDirectoryPaths = [isExtended ? tree.Extended(pruned) : tree.Rendered(pruned)]
            }
        };

        var parent = tree.Parent;
        string[] expected =
        [
            .. folders.Where(folder => folder != pruned).Select(folder => $@"{parent}\{folder}\{LiteralFolderTree.FileName}")
                .Order(StringComparer.Ordinal)
        ];

        await using var index = await FileIndex.OpenAsync(options, Token);

        var entered = index.Search(new SearchQuery(null) { IsDirectory = false }, Token).Select(entry => entry.Path);
        Assert.AreSequenceEqual(expected, entered.Order(StringComparer.Ordinal));
    }

    // Each folder's siblings hold differently named subfolders, so a listing shows which one the walk opened.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task Walk_ListsEachFolderItsNameSpells()
    {
        string[] folders =
        [
            "dir", @"dir\plain", "dir ", @"dir \spaced", "dir.", @"dir.\dotted",
            @"dir \inner", @"dir \inner\plain", @"dir \inner ", @"dir \inner \deeper.", @"dir \inner \deeper.\leaf",
            "back~up", @"back~up\inner", "nul", @"nul\inner"
        ];
        using var tree = new LiteralFolderTree(folders);
        string[] expected = [.. folders.Select(folder => $@"{folder}\{LiteralFolderTree.FileName}").Order(StringComparer.Ordinal)];

        await using var index = await FileIndex.OpenAsync(Options(tree.Parent), Token);

        var files = index.Search(new SearchQuery(null) { IsDirectory = false }, Token)
            .OrderBy(entry => entry.Path, StringComparer.Ordinal).ToList();
        Assert.AreSequenceEqual(expected.Select(tree.Rendered), files.Select(entry => entry.Path));
        // Each file holds its own folder's name, so its listed size says which folder was read.
        Assert.AreSequenceEqual(
            expected.Select(file => (long)(file.Length - LiteralFolderTree.FileName.Length - 1)),
            files.Select(entry => entry.Size));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task PrunedPath_BeneathARewrittenName_PrunesOnlyTheFolderItSpells()
    {
        using var tree = new LiteralFolderTree("dir", @"dir\inner ", "dir ", @"dir \inner", @"dir \inner ");
        var options = Options(tree.Parent) with
        {
            DirectoryWalk = new DirectoryWalkOptions { PrunedDirectoryPaths = [tree.Extended(@"dir \inner ")] }
        };

        await using var index = await FileIndex.OpenAsync(options, Token);

        string[] expected =
        [
            .. new[] { "dir", @"dir\inner ", "dir ", @"dir \inner" }
                .Select(folder => $@"{folder}\{LiteralFolderTree.FileName}")
                .Order(StringComparer.Ordinal)
                .Select(tree.Rendered)
        ];
        var entered = index.Search(new SearchQuery(null) { IsDirectory = false }, Token).Select(entry => entry.Path);
        Assert.AreSequenceEqual(expected, entered.Order(StringComparer.Ordinal));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow("dir ")]
    [DataRow("dir.")]
    public void DirectorySource_ObservesTheFolderThePathSpells(string folder)
    {
        using var tree = new LiteralFolderTree("dir", folder);
        File.SetAttributes(tree.Extended(folder), FileAttributes.Directory | FileAttributes.Hidden);

        Assert.IsTrue(FileSystemDirectorySource.Instance.TryReadDirectory(tree.Rendered(folder), out var attributes, out _));

        Assert.IsTrue(attributes.HasFlag(FileAttributes.Hidden), attributes.ToString());
    }

    // {0} stands for the short name Windows gave "a long directory name".
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow("", "{0}", "")]
    [DataRow("", @"{0}\inner", @"|\dir|\dir ")]
    [DataRow("{0}", @"{0}\inner", @"|\dir|\dir ")]
    [DataRow("", @"{0}\dir ", @"|\dir|\inner")]
    public async Task PrunedPath_ExpandsAShortNameAsTheRootDoes(string root, string pruned, string entered)
    {
        const string longName = "a long directory name";
        using var tree = new LiteralFolderTree(longName, longName + @"\inner", longName + @"\dir", longName + @"\dir ");
        var shortName = ShortNameOf(tree.Rendered(longName));
        if (shortName == longName)
        {
            Assert.Inconclusive("The volume of the temporary directory creates no 8.3 names.");
        }

        var prefix = tree.Rendered(longName);
        string[] expected = entered.Length == 0
            ? []
            : [.. entered.Split('|').Select(folder => $@"{prefix}{folder}\{LiteralFolderTree.FileName}").Order(StringComparer.Ordinal)];
        var options = Options(Path.Join(tree.Parent, root.Replace("{0}", shortName, StringComparison.Ordinal))) with
        {
            DirectoryWalk = new DirectoryWalkOptions
            {
                PrunedDirectoryPaths = [tree.Rendered(pruned.Replace("{0}", shortName, StringComparison.Ordinal))]
            }
        };

        await using var index = await FileIndex.OpenAsync(options, Token);

        var found = index.Search(new SearchQuery(null) { IsDirectory = false }, Token).Select(entry => entry.Path);
        Assert.AreSequenceEqual(expected, found.Order(StringComparer.Ordinal));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(@"C:\T\cache", @"C:\T\cache")]
    [DataRow(@"C:\T\cache\", @"C:\T\cache")]
    [DataRow("C:/T//cache/", @"C:\T\cache")]
    [DataRow(@"C:\T\.\other\..\cache", @"C:\T\cache")]
    [DataRow(@"C:\..\T\cache\.", @"C:\T\cache")]
    [DataRow(@"\\?\C:\T\cache\", @"C:\T\cache")]
    [DataRow(@"C:\T\", @"C:\T")]
    [DataRow(@"C:\T\x.\sub ", @"C:\T\x.\sub ")]
    [DataRow(@"C:\Tother\cache", null)]
    [DataRow(@"\\server\share\cache", null)]
    public void PathsWithin_ResolvesRelativeSegmentsAndKeepsNamesAsSpelled(string pruned, string? expected)
    {
        var walk = DirectoryWalkOptions.Admit(new DirectoryWalkOptions { PrunedDirectoryPaths = [pruned] });

        var within = walk.PathsWithin(RootKey.FromDirectory(@"C:\T"), @"C:\T");

        Assert.AreSequenceEqual(expected is null ? [] : [expected], within);
    }

    static string VolumeGuidPath(string drive)
    {
        var name = new char[64];
        Assert.IsTrue(GetVolumeNameForVolumeMountPointW(drive, name, (uint)name.Length),
            $"GetVolumeNameForVolumeMountPointW failed: {Marshal.GetLastPInvokeError()}");
        return new string(name, 0, Array.IndexOf(name, '\0'));
    }

    static string ShortNameOf(string path)
    {
        var shortPath = new char[1024];
        var length = GetShortPathNameW(path, shortPath, (uint)shortPath.Length);
        Assert.IsGreaterThan(0u, length, $"GetShortPathNameW failed: {Marshal.GetLastPInvokeError()}");
        return Path.GetFileName(new string(shortPath, 0, (int)length));
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetShortPathNameW(string longPath, [Out] char[] shortPath, uint capacity);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, uint capacity);
}
