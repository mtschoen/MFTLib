using System.Text.RegularExpressions;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The walk's pruning rules: a pruned directory is written as a row and has no children, the root is never
///     pruned, a path outside the root has no effect, exact names and paths follow the root comparison, and
///     regex patterns follow each <see cref="Regex" /> instance's own options.
///     The fixture tree is root, Documents (readme.md, Projects/report.pdf) and Pictures (holiday.jpg).
/// </summary>
public sealed partial class EnumerationProducerTests
{
    static readonly bool RootComparisonIgnoresCase = OperatingSystem.IsWindows();

    string TreePath(params string[] parts) => Path.Combine([_treeRoot, .. parts]);

    async Task AssertProduced(DirectoryWalkOptions walk, string[] present, string[] absent, string? rootDirectory = null)
    {
        foreach (var maximumWorkers in new[] { 1, 2 })
        {
            var snapshot = Produce(out _, directoryWalk: walk, rootDirectory: rootDirectory, maximumWorkers: maximumWorkers);
            try
            {
                foreach (var path in present)
                {
                    Assert.IsTrue(EnumerationLookupTestAccess.FindByPath(snapshot, path).HasValue, $"{path} must be a row");
                }

                foreach (var path in absent)
                {
                    Assert.IsFalse(EnumerationLookupTestAccess.FindByPath(snapshot, path).HasValue, $"{path} must not be a row");
                }
            }
            finally
            {
                await snapshot.ReleaseNowAsync();
            }
        }
    }

    [TestMethod]
    public Task Produce_PrunedDirectoryName_RecordsTheDirectoryButNotItsChildren() =>
        AssertProduced(new DirectoryWalkOptions { PrunedDirectoryNames = ["Documents"] },
            present: [TreePath("Documents"), TreePath("Pictures", "holiday.jpg")],
            absent: [TreePath("Documents", "readme.md"), TreePath("Documents", "Projects")]);

    [TestMethod]
    public async Task Produce_PrunedDirectoryNamePattern_AppliesPatternOptionsAndKeepsFilesAndSiblings()
    {
        var gitDirectory = TreePath(".GIT");
        Directory.CreateDirectory(gitDirectory);
        await File.WriteAllTextAsync(Path.Combine(gitDirectory, "HEAD"), "ref: refs/heads/main", TestContext.CancellationToken);
        await File.WriteAllTextAsync(TreePath("Documents", ".GIT"), "gitdir: ../.GIT", TestContext.CancellationToken);

        await AssertProduced(
            new DirectoryWalkOptions
            {
                PrunedDirectoryNamePatterns =
                [
                    new Regex(@"^nomatch$"),
                    new Regex(@"^\.git$", RegexOptions.IgnoreCase)
                ]
            },
            present:
            [
                gitDirectory,
                TreePath("Documents", ".GIT"),
                TreePath("Documents", "readme.md"),
                TreePath("Pictures", "holiday.jpg")
            ],
            absent: [Path.Combine(gitDirectory, "HEAD")]);

        await AssertProduced(
            new DirectoryWalkOptions { PrunedDirectoryNamePatterns = [new Regex(@"^\.git$", RegexOptions.None)] },
            present: [gitDirectory, Path.Combine(gitDirectory, "HEAD"), TreePath("Documents", "readme.md")],
            absent: []);
    }

    [TestMethod]
    public async Task Produce_PrunedDirectory_IsARowWithNoChildren()
    {
        foreach (var maximumWorkers in new[] { 1, 2 })
        {
            var snapshot = Produce(out var block,
                directoryWalk: new DirectoryWalkOptions { PrunedDirectoryPaths = [TreePath("Documents")] },
                maximumWorkers: maximumWorkers);
            try
            {
                // Root, Documents, Pictures, holiday.jpg.
                Assert.AreEqual(4u, block.Header.RowCount);
                var documents = EnumerationLookupTestAccess.FindByPath(snapshot, TreePath("Documents"));
                Assert.IsTrue(documents.HasValue);
                Assert.IsTrue(documents.GetValueOrDefault().IsDirectory);
                Assert.IsEmpty(documents.GetValueOrDefault().Children(CancellationToken.None));
            }
            finally
            {
                await snapshot.ReleaseNowAsync();
            }
        }
    }

    [TestMethod]
    public Task Produce_PrunedPath_PrunesOnlyTheDirectoryWhosePathEqualsIt() =>
        AssertProduced(new DirectoryWalkOptions { PrunedDirectoryPaths = [TreePath("Documents", "Projects") + Path.DirectorySeparatorChar] },
            present: [TreePath("Documents", "Projects"), TreePath("Documents", "readme.md"), TreePath("Pictures", "holiday.jpg")],
            absent: [TreePath("Documents", "Projects", "report.pdf")]);

    [TestMethod]
    public Task Produce_TheRootIsNeverPruned() =>
        AssertProduced(new DirectoryWalkOptions
        {
            PrunedDirectoryNames = [Path.GetFileName(_treeRoot)],
            PrunedDirectoryNamePatterns = [new Regex($"^{Regex.Escape(Path.GetFileName(_treeRoot))}$", RegexOptions.IgnoreCase)],
            PrunedDirectoryPaths = [_treeRoot],
            PruneDotDirectories = true
        },
            present: [TreePath("Documents", "Projects", "report.pdf"), TreePath("Pictures", "holiday.jpg")],
            absent: []);

    [TestMethod]
    public Task Produce_APrunedPathOutsideTheRoot_HasNoEffect() =>
        AssertProduced(new DirectoryWalkOptions { PrunedDirectoryPaths = [TreePath("Pictures")] },
            present: [TreePath("Documents", "Projects", "report.pdf")],
            absent: [],
            rootDirectory: TreePath("Documents"));

    [TestMethod]
    public async Task Produce_NamesFollowTheRootComparison()
    {
        var walk = new DirectoryWalkOptions { PrunedDirectoryNames = ["DOCUMENTS"] };
        string[] children = [TreePath("Documents", "readme.md")];

        await AssertProduced(walk, present: RootComparisonIgnoresCase ? [] : children,
            absent: RootComparisonIgnoresCase ? children : []);
    }

    [TestMethod]
    public async Task Produce_PathsFollowTheRootComparison()
    {
        var walk = new DirectoryWalkOptions { PrunedDirectoryPaths = [TreePath("PICTURES")] };
        string[] children = [TreePath("Pictures", "holiday.jpg")];

        await AssertProduced(walk, present: RootComparisonIgnoresCase ? [] : children,
            absent: RootComparisonIgnoresCase ? children : []);
    }

    [TestMethod]
    public async Task Produce_HiddenAttribute_PrunesHiddenDirectories()
    {
        // Hidden is an attribute bit on Windows and the dot-name convention elsewhere, which .NET reports as Hidden.
        var hidden = TreePath(".cache");
        Directory.CreateDirectory(hidden);
        await File.WriteAllTextAsync(Path.Combine(hidden, "blob.bin"), "x", TestContext.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        }

        await AssertProduced(new DirectoryWalkOptions { PrunedDirectoryAttributes = FileAttributes.Hidden },
            present: [hidden, TreePath("Documents", "readme.md")],
            absent: [Path.Combine(hidden, "blob.bin")]);
    }

    [TestMethod]
    public async Task Produce_PruneDotDirectories_PrunesDotNamedDirectoriesButKeepsDotFiles()
    {
        var gitDirectory = TreePath(".git");
        Directory.CreateDirectory(gitDirectory);
        await File.WriteAllTextAsync(Path.Combine(gitDirectory, "HEAD"), "ref: refs/heads/main", TestContext.CancellationToken);
        await File.WriteAllTextAsync(TreePath(".gitignore"), "bin/", TestContext.CancellationToken);

        await AssertProduced(new DirectoryWalkOptions { PruneDotDirectories = true },
            present: [gitDirectory, TreePath(".gitignore"), TreePath("Documents", "readme.md")],
            absent: [Path.Combine(gitDirectory, "HEAD")]);
    }

    [TestMethod]
    public async Task Produce_WithoutRules_EntersHiddenAndDotDirectories()
    {
        var gitDirectory = TreePath(".git");
        Directory.CreateDirectory(gitDirectory);
        await File.WriteAllTextAsync(Path.Combine(gitDirectory, "HEAD"), "ref: refs/heads/main", TestContext.CancellationToken);
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(gitDirectory, File.GetAttributes(gitDirectory) | FileAttributes.Hidden);
        }

        await AssertProduced(new DirectoryWalkOptions(), present: [Path.Combine(gitDirectory, "HEAD")], absent: []);
    }

    [TestMethod]
    public async Task Produce_StoresTheAccessDeniedCountInTheHeader()
    {
        using var block = TestBlocks.Create(
            Path.Combine(CacheDirectoryPath, $"T-{Interlocked.Increment(ref _blockId):D8}.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var created = (Block: block, Writer: new BlockWriter(block));
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            RootDirectory = TreePath("absent"),
            Root = new VolumeKey('T')
        });

        using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);
        producer.Produce(created.Writer, progress: null, lease, CancellationToken.None);

        Assert.AreEqual(1u, block.Header.AccessDeniedSubtreeCount);
    }
}
