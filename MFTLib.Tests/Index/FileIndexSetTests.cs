using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileIndexSetTests
{
    [TestMethod]
    public async Task NestedSharedMembers_ReturnEachFileOnceUnderTheOuter()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        var set = new FileIndexSet([source, volume]);

        var matches = set.Search(new SearchQuery("*.txt", NameMatchMode.Glob), TestContext.CancellationToken);

        Assert.HasCount(3, matches);
        Assert.IsTrue(matches.All(entry => entry.Root == volume.Status.Root));
        Assert.AreEqual(volume.Status.Root, set.Find(Path.Combine(fixture.SourcePath, "a.txt"), TestContext.CancellationToken)!.Value.Root);
    }

    [TestMethod]
    public async Task NestedSharedMembers_OuterDisposed_InnerCovers()
    {
        using var fixture = new SharedScanFixture();
        await using var cleanup = new IndexDisposalScope();
        var volume = cleanup.Add(await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken));
        var source = cleanup.Add(await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken));
        await volume.DisposeAsync();
        var set = new FileIndexSet([source]);

        Assert.HasCount(2, set.Search(new SearchQuery("*.txt", NameMatchMode.Glob), TestContext.CancellationToken));
        Assert.AreEqual(source.Status.Root, set.Find(Path.Combine(fixture.SourcePath, "a.txt"), TestContext.CancellationToken)!.Value.Root);
    }

    [TestMethod]
    public async Task SharedMembers_SubtreeQuery_GoesToTheAnchorsMember()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, TestContext.CancellationToken);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), TestContext.CancellationToken);
        var set = new FileIndexSet([volume, source]);
        var anchor = source.Find(Path.Combine(fixture.SourcePath, "deeper"), TestContext.CancellationToken)!.Value;

        var matches = set.Search(new SearchQuery("*.txt", NameMatchMode.Glob) { Subtree = anchor }, TestContext.CancellationToken);

        Assert.HasCount(1, matches);
        Assert.AreEqual(source.Status.Root, matches[0].Root);
        Assert.AreEqual("c.txt", matches[0].Name);
    }

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task Constructor_ValidatesArgumentsAndCopiesList()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new FileIndexSet(null!));

        using var fixture = new TwoRootQueryFixture();
        await using var first = await fixture.OpenAsync();
        await using var second = await fixture.OpenSecondAsync();

        var nullElement = Assert.ThrowsExactly<ArgumentException>(() => new FileIndexSet([first, null!]));
        Assert.AreEqual("indices", nullElement.ParamName);

        var duplicate = Assert.ThrowsExactly<ArgumentException>(() => new FileIndexSet([first, first]));
        Assert.AreEqual("indices", duplicate.ParamName);
        Assert.Contains("Root T is listed more than once.", duplicate.Message);

        var mutable = new List<FileIndex> { first, second };
        var set = new FileIndexSet(mutable);
        mutable.Clear();
        Assert.AreSequenceEqual([first, second], set.Indices);

        var empty = new FileIndexSet([]);
        Assert.IsEmpty(empty.Indices);
        Assert.IsNull(empty.Find(Path.Combine(fixture.FirstRoot, "Documents", "readme.md"), Token));
        Assert.IsEmpty(empty.Search(new SearchQuery(null), Token));
        Assert.IsEmpty(empty.Enumerate(new SearchQuery(null), Token).ToArray());
        var rowCount = 0;
        foreach (var _ in empty.EnumerateRows(new SearchQuery(null), Token))
        {
            rowCount++;
        }

        Assert.AreEqual(0, rowCount);
    }

    static Task<FileIndex> OpenWalkAsync(string directory, CancellationToken token) =>
        FileIndex.OpenAsync(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(directory),
            Producer = ProducerSelection.WalkOnly,
            CacheMode = CacheMode.Disabled,
            BlockStore = MemoryBlockDirectory.Anonymous
        }, token);

    static void NestedWorkspace(string workspace, out string outerPath, out string innerPath)
    {
        outerPath = Path.Combine(workspace, "src");
        innerPath = Path.Combine(outerPath, "deeper");
        Directory.CreateDirectory(innerPath);
        File.WriteAllText(Path.Combine(innerPath, "inner.txt"), "x");
        File.WriteAllText(Path.Combine(outerPath, "outer.txt"), "x");
    }

    [TestMethod]
    public async Task NestedMembers_ReturnEachFileOnceAttributedToTheOutermost()
    {
        using var temp = new TempDirectory("mftlib-set-nested");
        NestedWorkspace(temp.Path, out var outerPath, out var innerPath);
        await using var outer = await OpenWalkAsync(outerPath, Token);
        await using var inner = await OpenWalkAsync(innerPath, Token);
        foreach (var set in new[] { new FileIndexSet([outer, inner]), new FileIndexSet([inner, outer]) })
        {
            var query = new SearchQuery(".txt");
            var found = set.Search(query, Token);
            Assert.AreSequenceEqual(["inner.txt", "outer.txt"], [.. found.Select(entry => entry.Name)], SequenceOrder.InAnyOrder);
            Assert.IsTrue(found.All(entry => entry.Root == outer.Status.Root));
            Assert.HasCount(2, set.Enumerate(query, Token).ToArray());
            var rows = 0;
            foreach (var _ in set.EnumerateRows(query, Token))
            {
                rows++;
            }

            Assert.AreEqual(2, rows);
            var innerFile = Path.Combine(innerPath, "inner.txt");
            Assert.AreEqual(found.Single(entry => entry.Name == "inner.txt"), set.Find(innerFile, Token));
        }
    }

    [TestMethod]
    public async Task NestedMembers_SharingAPrefixButNotASegment_AreNotNested()
    {
        using var temp = new TempDirectory("mftlib-set-prefix");
        NestedWorkspace(temp.Path, out var outerPath, out _);
        var siblingPath = outerPath + "2";
        Directory.CreateDirectory(siblingPath);
        await File.WriteAllTextAsync(Path.Combine(siblingPath, "sibling.txt"), "x", Token);
        await using var outer = await OpenWalkAsync(outerPath, Token);
        await using var sibling = await OpenWalkAsync(siblingPath, Token);
        var set = new FileIndexSet([outer, sibling]);

        var matches = set.Search(new SearchQuery(".txt"), Token);

        Assert.AreSequenceEqual([outer.Status.Root, outer.Status.Root, sibling.Status.Root],
            [.. matches.Select(entry => entry.Root)]);
        Assert.AreEqual(matches.Count, ((List<FileEntry>)matches).Capacity, "the member merge reserves the result once");
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task NestedMembers_RootsThatDifferOnlyInCase_AreNestedOnWindows()
    {
        using var temp = new TempDirectory("mftlib-set-case");
        NestedWorkspace(temp.Path, out var outerPath, out var innerPath);
        await using var outer = await OpenWalkAsync(outerPath.ToUpperInvariant(), Token);
        await using var inner = await OpenWalkAsync(innerPath, Token);
        var set = new FileIndexSet([outer, inner]);

        Assert.HasCount(2, set.Search(new SearchQuery(".txt"), Token));
    }

    [TestMethod]
    public async Task NestedMembers_UnavailableOuter_LetsTheInnerCoverItsOwnSubtree()
    {
        using var temp = new TempDirectory("mftlib-set-outer-down");
        NestedWorkspace(temp.Path, out _, out var innerPath);
        await using var outer = await FileIndex.OpenAsync(new FileIndexOptions
        {
            CacheMode = CacheMode.Disabled,
            BlockStore = MemoryBlockDirectory.Anonymous
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), temp.Path, 1)), Token);
        await using var inner = await OpenWalkAsync(innerPath, Token);
        Assert.IsNull(outer.Status.Block);
        var set = new FileIndexSet([outer, inner]);

        var found = set.Search(new SearchQuery(".txt"), Token);

        Assert.AreSequenceEqual(["inner.txt"], [.. found.Select(entry => entry.Name)]);
        Assert.AreEqual(inner.Status.Root, found[0].Root);
        Assert.AreEqual(found[0], set.Find(Path.Combine(innerPath, "inner.txt"), Token));
    }

    [TestMethod]
    public async Task Constructor_AcceptsSiblingViews()
    {
        using var workspace = new TempDirectory("mftlib-set-siblings");
        var sourcePath = Path.Combine(workspace.Path, "src");
        var otherPath = Path.Combine(workspace.Path, "other");
        Directory.CreateDirectory(sourcePath);
        Directory.CreateDirectory(otherPath);

        await using var source = await OpenWalkAsync(sourcePath, Token);
        await using var other = await OpenWalkAsync(otherPath, Token);

        var set = new FileIndexSet([source, other]);
        Assert.HasCount(2, set.Indices);
    }

    [TestMethod]
    public async Task Find_RoutesToTheOwningMemberAndDoesNotFallBackOnMissOrBlocklessMember()
    {
        using var rootDir = new TempDirectory("mftlib-set-find");
        var volumeRoot = Path.Combine(rootDir.Path, "volume");
        var repoRoot = Path.Combine(rootDir.Path, "work", "repo");
        Directory.CreateDirectory(Path.Combine(volumeRoot, "work"));
        Directory.CreateDirectory(Path.Combine(repoRoot, "src"));
        await File.WriteAllTextAsync(Path.Combine(volumeRoot, "work", "other.txt"), "volume-file", Token);
        await File.WriteAllTextAsync(Path.Combine(repoRoot, "src", "program.cs"), "repo-file", Token);

        await using var volumeIndex = await FileIndex.OpenAsync(new FileIndexOptions
        {

            CacheMode = CacheMode.Disabled,

            BlockStore = MemoryBlockDirectory.Anonymous
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), volumeRoot, 1, ProducerKind.Walk)), Token);
        await using var repoIndex = await FileIndex.OpenAsync(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(repoRoot),
            Producer = ProducerSelection.WalkOnly,
            CacheMode = CacheMode.Disabled,
            BlockStore = MemoryBlockDirectory.Anonymous
        }, Token);

        var set = new FileIndexSet([volumeIndex, repoIndex]);

        var inRepo = set.Find(Path.Combine(repoRoot, "src", "program.cs"), Token);
        Assert.IsNotNull(inRepo);
        Assert.AreEqual(repoIndex.Status.Root, inRepo.Value.Root);
        Assert.AreEqual("program.cs", inRepo.Value.Name);

        var inVolume = set.Find(Path.Combine(volumeRoot, "work", "other.txt"), Token);
        Assert.IsNotNull(inVolume);
        Assert.AreEqual(new VolumeKey('T'), inVolume.Value.Root);
        Assert.AreEqual("other.txt", inVolume.Value.Name);

        // A path inside repoRoot that does not exist in repoIndex is a miss, not a lookup in another member.
        Assert.IsNull(set.Find(Path.Combine(repoRoot, "missing.txt"), Token));

        // A path outside every member root returns null without borrowing any member.
        Assert.IsNull(set.Find(Path.Combine(rootDir.Path, "outside", "file.txt"), Token));
        Assert.IsNull(set.Find(string.Empty, Token));

        Assert.ThrowsExactly<ArgumentNullException>(() => set.Find(null!, Token));
        Assert.IsNull(set.Find("relative/path.txt", Token));
    }

    [TestMethod]
    public async Task Find_WhenTheOwningMemberIsBlockless_ReturnsNull()
    {
        using var rootDir = new TempDirectory("mftlib-set-blockless");
        using var cache = new MemoryCacheDirectory(new FakeTimeProvider());
        var volumeRoot = Path.Combine(rootDir.Path, "volume");
        var repoRoot = Path.Combine(rootDir.Path, "work", "repo");
        Directory.CreateDirectory(volumeRoot);
        Directory.CreateDirectory(repoRoot);
        var sharedFile = Path.Combine(repoRoot, "shared.txt");
        await File.WriteAllTextAsync(sharedFile, "visible-only-to-the-declined-member", Token);

        await using var volumeIndex = await FileIndex.OpenAsync(new FileIndexOptions
        {

            CacheMode = CacheMode.Disabled,

            BlockStore = MemoryBlockDirectory.Anonymous
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), volumeRoot, 1, ProducerKind.Walk)), Token);
        await using var declinedRepoIndex = await FileIndex.OpenAsync(cache.Apply(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(repoRoot),
            Producer = ProducerSelection.WalkOnly,
            CacheMode = CacheMode.ExistingOnly
        }), Token);
        Assert.AreEqual(RootState.Failed, declinedRepoIndex.Status.State);

        var set = new FileIndexSet([volumeIndex, declinedRepoIndex]);
        Assert.IsNull(set.Find(sharedFile, Token));
    }

    [TestMethod]
    public async Task Queries_FanOutInMemberOrderAndSkipBlocklessMembers()
    {
        using var fixture = new TwoRootQueryFixture();
        using var cache = new MemoryCacheDirectory(new FakeTimeProvider());
        using var blocklessRoot = new TempDirectory("mftlib-set-fanout-blockless");
        await using var first = await fixture.OpenAsync();
        await using var second = await fixture.OpenSecondAsync();
        await using var blockless = await FileIndex.OpenAsync(cache.Apply(new FileIndexOptions
        {
            CacheMode = CacheMode.ExistingOnly
        }).WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('V'), blocklessRoot.Path, 3)), Token);

        var forward = new FileIndexSet([first, blockless, second]);
        var reverse = new FileIndexSet([second, blockless, first]);
        var query = new SearchQuery("readme.md", NameMatchMode.Exact);

        var forwardRoots = forward.Search(query, Token).Select(entry => entry.Root).ToArray();
        var reverseRoots = reverse.Search(query, Token).Select(entry => entry.Root).ToArray();
        Assert.AreSequenceEqual([new VolumeKey('T'), new VolumeKey('T'), new VolumeKey('U')], forwardRoots);
        Assert.AreSequenceEqual([new VolumeKey('U'), new VolumeKey('T'), new VolumeKey('T')], reverseRoots);
        Assert.AreSequenceEqual(forwardRoots, [.. forward.Enumerate(query, Token).Select(entry => entry.Root)]);
        Assert.AreSequenceEqual(reverseRoots, [.. reverse.Enumerate(query, Token).Select(entry => entry.Root)]);

        var rowRoots = new List<RootKey>();
        foreach (var row in reverse.EnumerateRows(query, Token))
        {
            rowRoots.Add(row.Root);
        }

        Assert.AreSequenceEqual(reverseRoots, rowRoots);
    }

    [TestMethod]
    public async Task EnumerateRows_MoveNextAfterTheLastMember_KeepsReportingTheEnd()
    {
        using var fixture = new TwoRootQueryFixture();
        var set = await fixture.OpenSetAsync();
        var query = new SearchQuery("readme.md", NameMatchMode.Exact);
        using var enumerator = set.EnumerateRows(query, Token).GetEnumerator();
        var rows = 0;
        while (enumerator.MoveNext())
        {
            rows++;
        }

        Assert.AreEqual(3, rows);
        Assert.IsFalse(enumerator.MoveNext());
        Assert.IsFalse(enumerator.MoveNext());
    }

    [TestMethod]
    public async Task SubtreeQueries_RouteOnlyToOwningMemberAndValidateForeignDefaultAndDisposedAnchors()
    {
        using var fixture = new TwoRootQueryFixture();
        using var foreignFixture = new TwoRootQueryFixture();
        await using var first = await fixture.OpenAsync();
        await using var second = await fixture.OpenSecondAsync();
        var foreign = await foreignFixture.OpenAsync();

        var set = new FileIndexSet([first, second]);
        var secondPictures = set.Find(Path.Combine(fixture.SecondRoot, "Pictures"), Token)!.Value;

        var firstAdmitted = 0;
        first.Hooks.ReaderAdmitted = () => firstAdmitted++;

        var matches = set.Search(new SearchQuery("readme.md", NameMatchMode.Exact) { Subtree = secondPictures }, Token);
        Assert.HasCount(1, matches);
        Assert.AreEqual(new VolumeKey('U'), matches[0].Root);
        Assert.AreEqual(0, firstAdmitted, "subtree on U must not borrow T");

        var enumerated = set.Enumerate(new SearchQuery("readme.md", NameMatchMode.Exact) { Subtree = secondPictures }, Token).ToArray();
        Assert.HasCount(1, enumerated);
        Assert.AreEqual(0, firstAdmitted);

        var rowCount = 0;
        foreach (var row in set.EnumerateRows(new SearchQuery("readme.md", NameMatchMode.Exact) { Subtree = secondPictures }, Token))
        {
            Assert.AreEqual(new VolumeKey('U'), row.Root);
            rowCount++;
        }

        Assert.AreEqual(1, rowCount);
        Assert.AreEqual(0, firstAdmitted);

        // Default FileEntry is rejected at call time.
        var defaultQuery = new SearchQuery(null) { Subtree = default(FileEntry) };
        Assert.ThrowsExactly<ArgumentException>(() => set.Search(defaultQuery, Token));
        Assert.ThrowsExactly<ArgumentException>(() => set.Enumerate(defaultQuery, Token));
        Assert.ThrowsExactly<ArgumentException>(() => { _ = set.EnumerateRows(defaultQuery, Token); });

        // Foreign FileEntry (from an index not in the set, both matching and unconfigured root keys) is rejected.
        var singleRootSet = new FileIndexSet([first]);
        var unconfiguredRootQuery = new SearchQuery(null) { Subtree = secondPictures };
        Assert.ThrowsExactly<ArgumentException>(() => singleRootSet.Search(unconfiguredRootQuery, Token));
        Assert.ThrowsExactly<ArgumentException>(() => singleRootSet.Enumerate(unconfiguredRootQuery, Token).ToArray());
        Assert.ThrowsExactly<ArgumentException>(() =>
        {
            foreach (var _ in singleRootSet.EnumerateRows(unconfiguredRootQuery, Token))
            {
            }
        });

        var foreignEntry = foreign.RootEntry(Token);
        var foreignQuery = new SearchQuery(null) { Subtree = foreignEntry };
        Assert.ThrowsExactly<ArgumentException>(() => set.Search(foreignQuery, Token));
        Assert.ThrowsExactly<ArgumentException>(() => set.Enumerate(foreignQuery, Token).ToArray());
        Assert.ThrowsExactly<ArgumentException>(() =>
        {
            foreach (var _ in set.EnumerateRows(foreignQuery, Token))
            {
            }
        });

        // Disposed foreign anchor throws ObjectDisposedException.
        await foreign.DisposeAsync();
        Assert.ThrowsExactly<ObjectDisposedException>(() => set.Search(foreignQuery, Token));
        Assert.ThrowsExactly<ObjectDisposedException>(() => set.Enumerate(foreignQuery, Token).ToArray());
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
        {
            foreach (var _ in set.EnumerateRows(foreignQuery, Token))
            {
            }
        });
    }

    [TestMethod]
    public async Task CallTimeValidationAndCancellation_RejectInvalidInputs()
    {
        using var fixture = new TwoRootQueryFixture();
        await using var first = await fixture.OpenAsync();
        var set = new FileIndexSet([first]);

        Assert.ThrowsExactly<ArgumentNullException>(() => set.Search(null!, Token));
        Assert.ThrowsExactly<ArgumentNullException>(() => set.Enumerate(null!, Token));
        Assert.ThrowsExactly<ArgumentNullException>(() => { _ = set.EnumerateRows(null!, Token); });

        var invalidMode = new SearchQuery("readme", (NameMatchMode)99);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => set.Search(invalidMode, Token));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => set.Enumerate(invalidMode, Token));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => { _ = set.EnumerateRows(invalidMode, Token); });

        var cancelled = new CancellationToken(canceled: true);
        Assert.ThrowsExactly<OperationCanceledException>(() => set.Find(Path.Combine(fixture.FirstRoot, "Documents", "readme.md"), cancelled));
        Assert.ThrowsExactly<OperationCanceledException>(() => set.Search(new SearchQuery(null), cancelled));
        Assert.ThrowsExactly<OperationCanceledException>(() => set.Enumerate(new SearchQuery(null), cancelled).ToArray());
        Assert.ThrowsExactly<OperationCanceledException>(() =>
        {
            foreach (var _ in set.EnumerateRows(new SearchQuery(null), cancelled))
            {
            }
        });
    }

    [TestMethod]
    public async Task PreparedRootComparisonPaths_FollowTheRootAfterWalkFallback()
    {
        using var fixture = new SharedScanFixture();
        var filePath = Path.Combine(fixture.SourcePath, "a.txt");
        fixture.Tree.AddFile(filePath, 10);
        await using var volume = await FileIndex.OpenAsync(
            fixture.Options(fixture.Volume) with { MftSource = null }, Token);
        await using var source = await FileIndex.OpenAsync(
            fixture.Options(RootKey.FromDirectory(fixture.SourcePath)) with { MftSource = null }, Token);

        Assert.AreEqual(ProducerKind.Walk, volume.Status.Producer);
        Assert.AreEqual(ProducerKind.Walk, source.Status.Producer);
        Assert.AreEqual(volume.Kind.ToMatchablePrefix(volume.Kind.NormalizeRoot(volume.RootDirectory)),
            volume.MatchableRootDirectoryPath);
        Assert.AreEqual(source.Kind.ToMatchablePrefix(source.Kind.NormalizeRoot(source.RootDirectory)),
            source.MatchableRootDirectoryPath);
        Assert.AreEqual(MftDumpPaths.Fold(source.RootDirectory), source.FoldedRootDirectoryPath);

        var set = new FileIndexSet([source, volume]);
        var found = set.Find(filePath, Token);
        Assert.IsNotNull(found);
        Assert.AreEqual(volume.Status.Root, found.Value.Root);
    }
}
