using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.InlineContentIndexes;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class FileIndexInlineContentCapabilityTests : IDisposable
{
    static readonly VolumeKey Volume = new('Q');

    readonly MemoryBlockStore _store = new(new FakeTimeProvider());
    readonly string _cacheDirectory = Path.Combine(Path.GetTempPath(), $"mftlib-inline-capability-{Guid.NewGuid():N}");

    public void Dispose() => _store.Dispose();

    FileIndexOptions Options(CacheMode cacheMode) => new()
    {
        Root = Volume,
        CacheMode = cacheMode,
        CacheDirectory = _cacheDirectory,
        BlockStore = _store,
        MftSource = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
            [new SyntheticRow(5, ".", 5) { IsDirectory = true }])),
        StatedRootPresence = true,
        VolumeFacts = (_, _) => new VolumeFacts(true, Volume, $"{Volume.Letter}:\\", 0x5EED, true,
            DriveType.Fixed, "NTFS")
    };

    [TestMethod]
    public async Task MftBlockWithReader_CanReadInlineContent()
    {
        await using var index = await OpenAsync(new ScriptedInlineContentReader());

        Assert.IsTrue(index.CanReadInlineContent);
    }

    [TestMethod]
    public async Task CachedMftBlockWithoutSource_CannotReadInlineContent()
    {
        await using (await FileIndex.OpenAsync(Options(CacheMode.Persistent), TestContext.CancellationToken))
        {
        }

        await using var index = await FileIndex.OpenAsync(
            Options(CacheMode.ExistingOnly) with { MftSource = null }, TestContext.CancellationToken);

        Assert.AreEqual(ProducerKind.Mft, index.Status.Producer);
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, index.Status.Block!.Origin);
        Assert.IsFalse(index.CanReadInlineContent);
    }

    [TestMethod]
    public async Task EnumerationBlock_CannotReadInlineContent()
    {
        using var directory = new TempDirectory("mftlib-inline-capability-walk");
        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(directory.Path),
            Producer = ProducerSelection.WalkOnly,
            CacheMode = CacheMode.Disabled
        }, TestContext.CancellationToken);

        Assert.IsFalse(index.CanReadInlineContent);
    }

    [TestMethod]
    public async Task NoBlock_CannotReadInlineContent()
    {
        await using var index = await FileIndex.OpenAsync(Options(CacheMode.ExistingOnly), TestContext.CancellationToken);

        Assert.IsNull(index.Status.Block);
        Assert.IsFalse(index.CanReadInlineContent);
    }

    [TestMethod]
    public async Task Rescan_CapabilityFollowsTheReplacementBlock()
    {
        await using var index = await FileIndex.OpenAsync(Options(CacheMode.ExistingOnly) with
        {
            MftSource = new MftIndexSource(Produce, inlineContentReader: new ScriptedInlineContentReader())
        }, TestContext.CancellationToken);
        Assert.IsFalse(index.CanReadInlineContent);

        var result = await index.RescanAsync(TestContext.CancellationToken);

        Assert.AreEqual(RootOperationOutcome.Succeeded, result.Outcome);
        Assert.IsTrue(index.CanReadInlineContent);
    }

    [TestMethod]
    public async Task DisposedIndex_CapabilityThrowsObjectDisposed()
    {
        var index = await OpenAsync(new ScriptedInlineContentReader());
        await index.DisposeAsync();

        Assert.ThrowsExactly<ObjectDisposedException>(() => index.CanReadInlineContent);
    }

    public TestContext TestContext { get; set; } = null!;
}
