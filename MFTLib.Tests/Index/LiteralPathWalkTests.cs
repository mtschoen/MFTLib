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
        using var reader = new StreamReader(entry.OpenStream(FileAccess.Read));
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
    [DataRow("", @"\\?\{0}\inner", @"|\dir|\dir ", DisplayName = "Issue 1726: long root, prefixed short prune")]
    [DataRow("{0}", @"\\?\{0}\inner", @"|\dir|\dir ", DisplayName = "Issue 1726: short root, prefixed short prune")]
    [DataRow(@"\\?\{0}", @"{0}\inner", @"|\dir|\dir ", DisplayName = "Issue 1726: prefixed short root, short prune")]
    [DataRow(@"\\?\{0}", @"a long directory name\inner", @"|\dir|\dir ", DisplayName = "Issue 1726: prefixed short root, long prune")]
    [DataRow(@"\\?\{0}", @"\\?\a long directory name\inner", @"|\dir|\dir ", DisplayName = "Issue 1726: prefixed short root, prefixed long prune")]
    [DataRow(@"\\?\{0}", @"\\?\{0}\inner", @"|\dir|\dir ", DisplayName = "Issue 1726: prefixed short root and prune")]
    [DataRow(@"\\?\{0}", @"\\?\{0}\dir ", @"|\dir|\inner", DisplayName = "Issue 1726: prefixed short root, trailing-space prune")]
    [DataRow(@"\\?\{0}", @"\\?\{0}\a long pruned folder", @"|\dir|\dir |\inner", DisplayName = "Issue 1726: prefixed short root and short child prune")]
    public async Task PrunedPath_ExpandsAShortNameAsTheRootDoes(string root, string pruned, string entered)
    {
        const string longName = "a long directory name";
        const string longPrunedName = "a long pruned folder";
        using var tree = new LiteralFolderTree(longName, longName + @"\inner", longName + @"\dir", longName + @"\dir ",
            longName + @"\" + longPrunedName);
        var shortName = ShortNameOf(tree.Rendered(longName));
        var shortPrunedName = ShortNameOf(tree.Rendered(longName + @"\" + longPrunedName));
        if (shortName == longName || shortPrunedName == longPrunedName)
        {
            Assert.Inconclusive("The volume of the temporary directory creates no 8.3 names.");
        }

        var longPruned = pruned.Replace("{0}", longName, StringComparison.Ordinal);
        longPruned = longPruned.StartsWith(@"\\?\", StringComparison.Ordinal) ? longPruned[4..] : longPruned;
        pruned = pruned.Replace(longPrunedName, shortPrunedName, StringComparison.Ordinal);
        var prefix = tree.Rendered(longName);
        string[] expected = entered.Length == 0
            ? []
            : [.. entered.Split('|').Select(folder => $@"{prefix}{folder}\{LiteralFolderTree.FileName}")];
        if (entered.Length > 0 && !pruned.Contains(shortPrunedName, StringComparison.Ordinal))
        {
            expected = [.. expected, $@"{prefix}\{longPrunedName}\{LiteralFolderTree.FileName}"];
        }

        expected = [.. expected.Order(StringComparer.Ordinal)];
        var options = Options(Named(root)) with
        {
            DirectoryWalk = new DirectoryWalkOptions { PrunedDirectoryPaths = [Named(pruned)] }
        };

        string Named(string path)
        {
            path = path.Replace("{0}", shortName, StringComparison.Ordinal);
            return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? tree.Extended(path[4..]) : tree.Rendered(path);
        }

        if (root.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var expectedWalk = DirectoryWalkOptions.Admit(new DirectoryWalkOptions
            {
                PrunedDirectoryPaths = [tree.Rendered(longPruned)]
            });
            var expectedShape = ScanShape.ForWalk(expectedWalk, RootKey.FromDirectory(prefix), prefix);
            Assert.AreEqual(expectedShape, ScanShape.ForWalk(DirectoryWalkOptions.Admit(options.DirectoryWalk), options.Root!.Value, prefix));
        }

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

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(false, DisplayName = "Unprefixed short root")]
    [DataRow(true, DisplayName = "Prefixed short root")]
    public async Task PrunedPath_BeneathAShortNamedRootCreatedAfterAdmission_IsApplied(bool isExtended)
    {
        const string longName = "a long directory name";
        using var temp = new TempDirectory("mftlib-absent-short");
        var parent = PlatformFinalPath.Resolve(temp.Path).Path ?? temp.Path;
        var longRoot = Path.Combine(parent, longName);
        Directory.CreateDirectory(longRoot);
        var shortName = ShortNameOf(longRoot);
        if (shortName == longName)
        {
            Assert.Inconclusive("The volume of the temporary directory creates no 8.3 names.");
        }

        Directory.Delete(longRoot, recursive: true);
        Assert.IsFalse(Directory.Exists(longRoot));

        var shortRootPath = isExtended ? @"\\?\" + Path.Combine(parent, shortName) : Path.Combine(parent, shortName);
        var prunedPath = shortRootPath + @"\inner";
        var configuredRoot = RootKey.FromDirectory(shortRootPath);
        var admitted = DirectoryWalkOptions.Admit(new DirectoryWalkOptions { PrunedDirectoryPaths = [prunedPath] });

        var innerDirectory = Path.Combine(longRoot, "inner");
        var keptDirectory = Path.Combine(longRoot, "kept");
        Directory.CreateDirectory(innerDirectory);
        Directory.CreateDirectory(keptDirectory);
        await File.WriteAllTextAsync(Path.Combine(longRoot, LiteralFolderTree.FileName), "root", Token);
        await File.WriteAllTextAsync(Path.Combine(innerDirectory, LiteralFolderTree.FileName), "inner", Token);
        await File.WriteAllTextAsync(Path.Combine(keptDirectory, LiteralFolderTree.FileName), "kept", Token);
        Assert.AreEqual(shortName, ShortNameOf(longRoot));

        Assert.AreSequenceEqual([innerDirectory], admitted.PathsWithin(configuredRoot, longRoot));

        using var block = TestBlocks.Create(slotCapacity: 64, namePoolCapacity: 4096);
        var writer = new BlockWriter(block);
        var producer = new WalkProducer(new WalkProducerOptions
        {
            Root = configuredRoot,
            RootDirectory = longRoot,
            DirectoryWalk = admitted,
            DirectorySource = FileSystemDirectorySource.Instance
        });
        using (var lease = await WalkLimit.EnterAsync(Token))
        {
            producer.Produce(writer, progress: null, lease, Token);
        }
        writer.Complete(new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc), null, cancellationToken: Token);

        var snapshot = new RootBlock(configuredRoot, block, rootDirectoryPath: longRoot);
        try
        {
            Assert.IsNotNull(WalkLookupTestAccess.FindByPath([snapshot], Path.Combine(keptDirectory, LiteralFolderTree.FileName)));
            Assert.IsNotNull(WalkLookupTestAccess.FindByPath([snapshot], innerDirectory));
            Assert.IsNull(WalkLookupTestAccess.FindByPath([snapshot], Path.Combine(innerDirectory, LiteralFolderTree.FileName)));
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }

        var longAdmitted = DirectoryWalkOptions.Admit(new DirectoryWalkOptions { PrunedDirectoryPaths = [innerDirectory] });
        Assert.AreEqual(
            ScanShape.ForWalk(longAdmitted, RootKey.FromDirectory(longRoot), longRoot),
            ScanShape.ForWalk(admitted, configuredRoot, longRoot));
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
