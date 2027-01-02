using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NamePool = MFTLib.Tests.TestSupport.SyntheticNamePool;
using Support = MFTLib.Tests.Index.PostingQueryTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>
///     Substring and glob queries whose matching names are sparse read their candidate rows from the posting regions
///     instead of a row pass. Over synthetic blocks they answer exactly what the row pass answered, in the same order, for
///     every operation, and the posting path is taken only where it is cheaper and complete.
/// </summary>
[TestClass]
public sealed class PostingSubstringQueryTests
{
    public TestContext TestContext { get; set; } = null!;

    static IEnumerable<string> Needles(Support.Corpus corpus)
    {
        foreach (var name in Support.SpecialNames)
        {
            yield return name;
            yield return name.ToUpperInvariant();
            yield return name[..2];
            yield return name[^3..];
        }

        var random = new Random(11);
        for (var index = 0; index < 12; index++)
        {
            var name = corpus.Names[random.Next(corpus.Names.Count)];
            yield return name[..Math.Min(name.Length, 7)].ToLowerInvariant();
        }

        yield return "";
        yield return "e";
        yield return "ı";
        yield return "ſ";
        yield return "É";
        yield return "\uD800";
        yield return "interned-later";
        yield return "FILE";
        yield return new string('x', 300);
    }

    static IEnumerable<string> Globs()
    {
        yield return "*";
        yield return "?";
        yield return "*.md";
        yield return "file1???.dat";
        yield return "*MAKE*";
        yield return "Interned-Later-1?.Dat";
    }

    static IEnumerable<SearchQuery> Queries(Support.Corpus corpus, RootBlock root)
    {
        foreach (var caseSensitive in new[] { false, true })
        {
            foreach (var needle in Needles(corpus))
            {
                yield return new SearchQuery(needle) { CaseSensitive = caseSensitive };
            }

            foreach (var glob in Globs())
            {
                yield return new SearchQuery(glob, NameMatchMode.Glob) { CaseSensitive = caseSensitive };
            }
        }

        yield return new SearchQuery("readme") { IsDirectory = false, IncludeDeleted = true };
        yield return new SearchQuery("index") { SizeMinimum = 2000, SizeMaximum = 7000 };
        yield return new SearchQuery("file12") { Subtree = FileEntry.Create(root, 3), IncludeDeleted = true };
    }

    void AssertEquivalent(Support.Corpus corpus, string label)
    {
        using var opened = new Support.OpenedRoot(corpus.Builder);
        var root = opened.Root;
        var pinned = PinnedRootBlock.Current(root);
        var postingQueries = 0;
        var rowPassQueries = 0;
        foreach (var query in Queries(corpus, root))
        {
            var expected = Support.ReferenceRows(root, query, TestContext.CancellationToken);
            var searched = SearchEngine.Search(pinned, query, admittedViewRow: null, TestContext.CancellationToken);
            var streamed = SearchEngine.Enumerate(pinned, query, admittedViewRow: null, TestContext.CancellationToken);
            var viewed = NamePool.EnumerateRows(root, query, TestContext.CancellationToken);
            var why = $"{label} query={query}";
            Assert.AreSequenceEqual(expected, searched.Select(entry => entry.RowIndex).ToArray(), why);
            Assert.AreSequenceEqual(expected, streamed.Select(entry => entry.RowIndex).ToArray(), why);
            Assert.AreSequenceEqual(expected, viewed.Select(row => row.Row).ToArray(), why);
            if (UsesPostings(pinned, query))
            {
                postingQueries++;
            }
            else
            {
                rowPassQueries++;
            }
        }

        Assert.IsGreaterThan(40, postingQueries, label);
        Assert.IsGreaterThan(10, rowPassQueries, label);
    }

    bool UsesPostings(PinnedRootBlock pinned, SearchQuery query)
    {
        using var scan = RootRowScan.ForQuery(pinned, query, SubtreeAnchor.Resolve(pinned, query), null,
            TestContext.CancellationToken);
        return scan.HasCandidates;
    }

    [TestMethod]
    public void SubstringAndGlobQueries_OverAFreshlyBuiltBase_EqualTheRowPass()
    {
        using var corpus = Support.BuildCorpus(seed: 1);
        AssertEquivalent(corpus, "fresh");
    }

    [TestMethod]
    [DataRow(2, 150)]
    [DataRow(3, 600)]
    public void SubstringAndGlobQueries_AfterRenamesStaleAssociationsAndDeltas_EqualTheRowPass(int seed, int changes)
    {
        using var corpus = Support.BuildCorpus(seed, rowCount: 20_000);
        Support.Churn(corpus, seed, changes);
        Assert.IsGreaterThan(0u, corpus.Builder.OpenForWriting().DeltaEntryCount);
        AssertEquivalent(corpus, $"churned seed {seed}");
    }

    [TestMethod]
    public void SubstringQueries_EqualAFoldedContainsOverEveryVisibleRowName()
    {
        using var corpus = Support.BuildCorpus(seed: 5, rowCount: 20_000);
        Support.Churn(corpus, seed: 5, changes: 300);
        using var opened = new Support.OpenedRoot(corpus.Builder);
        var root = opened.Root;
        var block = root.Block;
        var visibleNames = new List<(uint Row, string Name)>();
        for (var row = 0u; row < block.RowCount; row++)
        {
            if (RowPredicates.RowIsVisible(in block.Rows[(int)row], includeDeleted: false))
            {
                visibleNames.Add((row, MFTLib.Index.NamePool.ReadRowName(block, row).ToString()));
            }
        }

        foreach (var needle in Needles(corpus))
        {
            foreach (var caseSensitive in new[] { false, true })
            {
                var expected = visibleNames
                    .Where(entry => caseSensitive
                        ? entry.Name.Contains(needle, StringComparison.Ordinal)
                        : entry.Name.ToUpperInvariant().Contains(needle.ToUpperInvariant(), StringComparison.Ordinal))
                    .Select(entry => entry.Row)
                    .ToArray();
                var query = new SearchQuery(needle) { CaseSensitive = caseSensitive };

                var searched = SearchEngine.Search(PinnedRootBlock.Current(root), query, admittedViewRow: null,
                    TestContext.CancellationToken);

                Assert.AreSequenceEqual(expected, searched.Select(entry => entry.RowIndex).ToArray(),
                    $"needle='{needle}' caseSensitive={caseSensitive}");
            }
        }
    }

    [TestMethod]
    [DataRow("readme", NameMatchMode.Substring, true)]
    [DataRow("*.MD", NameMatchMode.Glob, true)]
    [DataRow("file", NameMatchMode.Substring, false)]
    [DataRow("", NameMatchMode.Substring, false)]
    [DataRow("*", NameMatchMode.Glob, false)]
    public void ForQuery_TakesThePostingsOnlyForSparseNamedMatches(string pattern, NameMatchMode mode, bool postings)
    {
        using var corpus = Support.BuildCorpus(seed: 6);
        using var opened = new Support.OpenedRoot(corpus.Builder);

        Assert.AreEqual(postings, UsesPostings(PinnedRootBlock.Current(opened.Root), new SearchQuery(pattern, mode)));
    }

    [TestMethod]
    public void GatherIfSparse_OverABlockWhosePostingsWereNeverBuilt_LeavesTheRowPass()
    {
        using var builder = new SyntheticBlockBuilder();
        builder.AddRoot();
        builder.AddRow("lonely.txt", 0, RowFlags.InUse, 1, Support.Moment, 0);
        var block = builder.OpenForWriting();
        using var names = new NameQueryMatches(block, new SearchQuery("lonely"), TestContext.CancellationToken);

        Assert.IsFalse(block.PostingsBuilt);
        Assert.IsNull(PostingCandidates.GatherIfSparse(block, names, TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(100, true)]
    [DataRow(101, false)]
    public void GatherIfSparse_AtTheSparseLimit_TakesTheExpectedPath(int matchingNames, bool sparse)
    {
        using var builder = new SyntheticBlockBuilder(slotCapacity: 1700, namePoolCapacity: 32 * 1024);
        var root = builder.AddRoot();
        for (var index = 0; index < matchingNames; index++)
        {
            builder.AddRow($"match-{index:D3}.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        }

        for (var index = matchingNames; index < 1600; index++)
        {
            builder.AddRow($"filler-{index:D4}.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        }

        builder.Complete(Support.Moment);
        var block = builder.OpenForWriting();
        using var names = new NameQueryMatches(block, new SearchQuery("match-"), TestContext.CancellationToken);

        using var candidates = PostingCandidates.GatherIfSparse(block, names, TestContext.CancellationToken);

        Assert.AreEqual(sparse, candidates is not null);
        if (sparse)
        {
            Assert.AreEqual(matchingNames, candidates!.Count);
        }
    }

    [TestMethod]
    public void GatherIfSparse_WithDenseMatches_DoesNotMaterializeTheirIdentifiers()
    {
        const int nameCount = 20_000;
        using var builder = new SyntheticBlockBuilder(slotCapacity: nameCount + 1, namePoolCapacity: 512 * 1024);
        var root = builder.AddRoot();
        for (var index = 0; index < nameCount; index++)
        {
            builder.AddRow($"file-{index:D5}.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        }

        builder.Complete(Support.Moment);
        var block = builder.OpenForWriting();
        using var names = new NameQueryMatches(block, new SearchQuery("file-"), TestContext.CancellationToken);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();

        using var candidates = PostingCandidates.GatherIfSparse(block, names, TestContext.CancellationToken);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        TestContext.WriteLine($"Dense candidate gathering allocated {allocated} bytes.");
        Assert.IsNull(candidates);
        Assert.IsLessThan(16 * 1024L, allocated, "The dense path must count postings directly from the match bitset.");
    }

    [TestMethod]
    public void GatherIfSparse_WithACorruptBaseList_ThrowsAndNamesTheName()
    {
        using var builder = BuildSparseBlock(out var early, out _);
        var block = builder.OpenForWriting();
        var nameId = Support.NameIdOf(block, early);
        block.PostingOffsets[(int)nameId + 1] = block.PostingBaseRowCount + 1;
        using var names = new NameQueryMatches(block, new SearchQuery("needle-early"), TestContext.CancellationToken);

        var failure = Assert.ThrowsExactly<InvalidDataException>(() =>
            PostingCandidates.GatherIfSparse(block, names, TestContext.CancellationToken));

        StringAssert.Contains(failure.Message, $"posting offsets for name {nameId}");
    }

    [TestMethod]
    public void Gather_OfFewCandidatesAcrossManyRows_SortsThemByComparison()
    {
        using var builder = BuildSparseBlock(out var early, out var late);
        var block = builder.OpenForWriting();

        using var candidates = PostingCandidates.Gather(block,
            [Support.NameIdOf(block, late), Support.NameIdOf(block, early), Support.NameIdOf(block, late)],
            TestContext.CancellationToken);

        Assert.IsLessThan((int)(block.RowCount / 64 + 1), candidates.Count * PostingCandidates.BitmapSortDivisor);
        Assert.AreSequenceEqual(new[] { early, late }, candidates.Rows.ToArray());
    }

    [TestMethod]
    public void Gather_ThroughTheRowBitmap_SortsDeduplicatesAndDropsRowsPastTheCapturedCount()
    {
        using var builder = new SyntheticBlockBuilder(slotCapacity: 64);
        var root = builder.AddRoot();
        var first = builder.AddRow("b.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        var second = builder.AddRow("a.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        var third = builder.AddRow("b.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        builder.Complete(Support.Moment);
        var block = builder.OpenForWriting();
        var nameB = Support.NameIdOf(block, first);
        var nameA = Support.NameIdOf(block, second);
        Support.AppendDelta(block, third, nameB);
        // A base row inside the slots but past the captured row count can never verify, so the bitmap leaves it out.
        block.PostingRows[(int)block.PostingOffsets[(int)nameA]] = block.RowCount + 5;

        using var candidates = PostingCandidates.Gather(block, [nameB, nameA], TestContext.CancellationToken);

        Assert.AreSequenceEqual(new[] { first, third }, candidates.Rows.ToArray());
    }

    [TestMethod]
    public void MatchesUnnamed_OfAnExactPass_IsFalse()
    {
        using var corpus = Support.BuildCorpus(seed: 8);
        using var names = new NameQueryMatches(corpus.Builder.OpenForWriting(), new SearchQuery("", NameMatchMode.Exact),
            TestContext.CancellationToken);

        Assert.IsTrue(names.IsExactCandidates);
        Assert.IsFalse(names.MatchesUnnamed);
    }

    /// <summary>A completed block of about two thousand filler rows with one early and one late row of their own names.</summary>
    static SyntheticBlockBuilder BuildSparseBlock(out uint early, out uint late)
    {
        var builder = new SyntheticBlockBuilder(slotCapacity: 2100);
        var root = builder.AddRoot();
        early = builder.AddRow("needle-early.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        for (var index = 0; index < 2000; index++)
        {
            builder.AddRow("filler.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        }

        late = builder.AddRow("needle-late.txt", root, RowFlags.InUse, 1, Support.Moment, 0);
        builder.Complete(Support.Moment);
        return builder;
    }
}
