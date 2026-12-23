using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.WatchGrowthFixture;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 1638: a mapping a watch growth replaced is released, and its renamed-aside file deleted, once a
///     collection finds no reader on it, while the index stays open.
/// </summary>
[TestClass]
public sealed class RetiredMappingReleaseTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    Task<WatchGrowthFixture> OpenAsync() =>
        WatchGrowthFixture.OpenAsync(CacheDirectoryPath, TreeRoot, UniqueVolumeSerial, store: CacheStore,
            directorySource: MemoryTree, cancellationToken: TestContext.CancellationToken);

    [TestMethod]
    public async Task ARetiredMappingWithoutReaders_IsReleasedAndItsFileDeleted_WhileTheIndexStaysOpen()
    {
        await using var fixture = await OpenAsync();
        var held = Find(fixture, "a.txt");
        var retired = fixture.CurrentRelease();
        await fixture.GrowAsync();

        Finalization.CollectAndFinalize();

        Assert.IsTrue(retired.IsReleaseComplete, "the lineage kept a mapping no reader was on");
        Assert.IsEmpty(CacheFiles("*.retired-*"));
        Assert.AreEqual(0L, fixture.RootBlock.Mapped.RetiredBytes);
        Assert.IsFalse(fixture.RootBlock.IsReleased);
        Assert.AreEqual("a.txt", held.Name, "a handle minted before the growth reads the replacement");
    }

    [TestMethod]
    public async Task ASuspendedEnumerator_KeepsOnlyTheMappingItPinned_AndFinishesOnItsRows()
    {
        await using var fixture = await OpenAsync();
        var releases = new List<RootBlockRelease>();
        var pinnedBytes = fixture.Block.Length;
        var enumerator = fixture.Index.Enumerate(new SearchQuery(null), TestContext.CancellationToken).GetEnumerator();
        try
        {
            Assert.IsTrue(enumerator.MoveNext());
            var rows = new List<uint> { enumerator.Current.RowIndex };
            for (var growth = 0; growth < 3; growth++)
            {
                releases.Add(fixture.CurrentRelease());
                await fixture.GrowAsync();
            }

            Finalization.CollectAndFinalize();

            CollectionAssert.AreEqual(new[] { false, true, true },
                releases.Select(release => release.IsReleaseComplete).ToArray(), "only the pinned mapping stays");
            Assert.AreEqual(pinnedBytes, fixture.RootBlock.Mapped.RetiredBytes);
            Assert.HasCount(1, CacheFiles("*.retired-*"));
            while (enumerator.MoveNext())
            {
                rows.Add(enumerator.Current.RowIndex);
            }

            CollectionAssert.AreEqual(new[] { RootRow, WatchGrowthFixture.FileRow, DirectoryRow, NestedFileRow }, rows,
                "the enumeration read rows of a mapping it did not pin");
        }
        finally
        {
            enumerator.Dispose();
        }

        Finalization.CollectAndFinalize();

        Assert.IsTrue(releases[0].IsReleaseComplete, "a finished enumerator still held the mapping it had pinned");
        GC.KeepAlive(enumerator);
        Assert.IsEmpty(CacheFiles("*.retired-*"));
        Assert.AreEqual(0L, fixture.RootBlock.Mapped.RetiredBytes);
    }

    static FileEntry Find(WatchGrowthFixture fixture, string name) =>
        fixture.Index.Search(new SearchQuery(name, NameMatchMode.Exact), CancellationToken.None).Single();
}
