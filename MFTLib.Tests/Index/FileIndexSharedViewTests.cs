using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileIndexSharedViewTests
{
    [TestMethod]
    public async Task Anchor_FromAnotherViewOfTheVolume_IsRejected()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var anchor = source.Find(Path.Combine(fixture.SourcePath, "deeper"), CancellationToken.None)!.Value;
        var query = new SearchQuery(null) { Subtree = anchor };

        var failure = Assert.ThrowsExactly<ArgumentException>(() => volume.Search(query, CancellationToken.None));

        Assert.Contains("another view", failure.Message);
        Assert.IsNotEmpty(source.Search(query, CancellationToken.None));
    }

    [TestMethod]
    public async Task Anchor_AfterAShareRescan_IsRejectedOnBothViews()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);
        var volumeAnchor = volume.RootEntry(CancellationToken.None);
        var sourceAnchor = source.RootEntry(CancellationToken.None);

        await volume.RescanAsync(CancellationToken.None);

        Assert.ThrowsExactly<ArgumentException>(() => volume.Search(new SearchQuery(null) { Subtree = volumeAnchor }, CancellationToken.None));
        Assert.ThrowsExactly<ArgumentException>(() => source.Search(new SearchQuery(null) { Subtree = sourceAnchor }, CancellationToken.None));
        Assert.AreEqual("src", sourceAnchor.Name, "retained handles still read their retired mapping");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ViewOfflineAndBack_FollowsItsResolvedPath(bool alias)
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        var namedPath = alias ? Path.Combine(fixture.TreeRoot, "alias") : fixture.SourcePath;
        fixture.Tree.AddDirectory(namedPath);
        var resolved = fixture.SourcePath;
        var options = fixture.Options(RootKey.FromDirectory(namedPath));
        if (alias)
        {
            options = options with { FinalPath = _ => new FinalPathResolution(resolved, null) };
        }
        await using var source = await FileIndex.OpenAsync(options, CancellationToken.None);

        await SharedScanFixture.ApplyAsync(volume, SharedScanFixture.Record(30, 5, "away", UsnReason.RenameNewName, FileAttributes.Directory));
        Assert.AreEqual(RootState.Offline, source.Status.State);
        Assert.IsNull(source.Status.Block);
        Assert.IsEmpty(source.Search(new SearchQuery(null), CancellationToken.None));
        Assert.AreEqual(RootState.Ready, volume.Status.State);
        await SharedScanFixture.ApplyAsync(volume, SharedScanFixture.Record(30, 5, "src", UsnReason.RenameNewName, FileAttributes.Directory));

        Assert.AreEqual(RootState.Ready, source.Status.State);
        Assert.IsNotNull(source.Find(Path.Combine(resolved, "a.txt"), CancellationToken.None));
        Assert.AreEqual(RootKey.FromDirectory(namedPath), source.Status.Root);
    }

    [TestMethod]
    public async Task OfflineAtOpen_NeverAttaches()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        var absent = Path.Combine(fixture.TreeRoot, "gone");
        await using var missing = await fixture.OpenAsync(RootKey.FromDirectory(absent), CancellationToken.None);

        Assert.AreEqual(RootState.Offline, missing.Status.State);
        Assert.AreEqual(1, fixture.Registry.LiveScanCount);
        fixture.Tree.AddDirectory(absent);
        Assert.AreEqual(RootOperationOutcome.Failed, (await missing.RescanAsync(CancellationToken.None)).Outcome);
        Assert.AreEqual(RootState.Offline, missing.Status.State);
        Assert.AreEqual(1, fixture.ProductionCount);
    }

    [TestMethod]
    public async Task Root_AndParent_ArePerView()
    {
        using var fixture = new SharedScanFixture();
        await using var volume = await fixture.OpenAsync(fixture.Volume, CancellationToken.None);
        await using var source = await fixture.OpenAsync(RootKey.FromDirectory(fixture.SourcePath), CancellationToken.None);

        Assert.IsNull(source.RootEntry(CancellationToken.None).Parent);
        Assert.IsNotNull(volume.Find(fixture.SourcePath, CancellationToken.None)!.Value.Parent);
        Assert.AreEqual(fixture.SourcePath, source.RootEntry(CancellationToken.None).Path);
    }
}
