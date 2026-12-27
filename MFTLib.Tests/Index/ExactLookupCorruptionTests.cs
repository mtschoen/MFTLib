using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Exact-name lookups (<see cref="FileIndex.Find" />, <see cref="FileIndexSet.Find" />, exact
///     <see cref="FileIndex.Search" />, <see cref="FileIndex.Enumerate" />, <see cref="FileIndex.EnumerateRows" />,
///     and <see cref="FileIndexSet.SearchExactNames" />) over a warm-started cached block with a damaged name entry:
///     the block opens Ready and each lookup throws <see cref="InvalidDataException" /> and writes a Diagnostics line.
/// </summary>
[TestClass]
public sealed class ExactLookupCorruptionTests : IndexTreeTestBase
{
    const uint TargetRow = 31;
    const string TargetName = "target.txt";
    static readonly VolumeKey VolumeT = new('T');
    static readonly DateTime Moment = new(2026, 10, 14, 12, 0, 0, DateTimeKind.Utc);

    protected override bool UsesMemoryTree => true;
    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    FileIndexOptions CreateOptions(CacheMode cacheMode, Action<string>? diagnostics = null) =>
        Fixture.WithTree(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(TreeRoot),
            Producer = ProducerSelection.Automatic,
            CacheMode = cacheMode,
            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            Diagnostics = diagnostics,
            MftSource = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
            [
                new SyntheticRow(5, ".", 5) { IsDirectory = true },
                new SyntheticRow(TargetRow, TargetName, 5) { Size = 10 },
                new SyntheticRow(32, "other.txt", 5) { Size = 20 }
            ])
            {
                JournalCursor = new SyntheticJournalCursor(7, 4096),
                ScanTimestamp = Moment
            })
        }, UniqueVolumeSerial, volume: VolumeT, volumeRootDirectory: TreeRoot));

    static void DamageNameEntry(BlockFile block, uint nameId, string damageKind)
    {
        ref var entry = ref block.NameEntries[(int)nameId];
        switch (damageKind)
        {
            case "ZeroLength":
                entry.LengthAndEncoding = 0;
                break;
            case "OddUtf16Offset":
                entry.LengthAndEncoding = 0x8001;
                entry.PoolOffsetBytes |= 1u;
                break;
            case "PoolOverrun":
                entry.PoolOffsetBytes = block.NamePoolUsed + 8;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(damageKind), damageKind, null);
        }
    }

    async Task<(FileIndex Index, uint DamagedNameId, string BlockPath, List<string> Diagnostics)>
        OpenWarmStartedWithDamagedTargetAsync(string damageKind, CancellationToken cancellationToken)
    {
        uint targetNameId;
        string blockPath;
        await using (var producer = await FileIndex.OpenAsync(CreateOptions(CacheMode.Persistent), cancellationToken))
        {
            Assert.AreEqual(RootState.Ready, producer.Status.State);
            var block = producer.CurrentBlock!.Block;
            targetNameId = block.Rows[(int)TargetRow].NameId;
            blockPath = block.Path;
            DamageNameEntry(block, targetNameId, damageKind);
        }

        var diagnostics = new List<string>();
        var index = await FileIndex.OpenAsync(CreateOptions(CacheMode.ExistingOnly, diagnostics.Add), cancellationToken);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        diagnostics.Clear();
        return (index, targetNameId, blockPath, diagnostics);
    }

    static void AssertCorruptNameFailure(InvalidDataException failure, List<string> diagnostics,
        string blockPath, uint nameId)
    {
        StringAssert.Contains(failure.Message, blockPath);
        StringAssert.Contains(failure.Message, $"corrupt name entry {nameId}");
        Assert.HasCount(1, diagnostics);
        Assert.AreEqual(failure.Message, diagnostics[0]);
        diagnostics.Clear();
    }

    [TestMethod]
    [DataRow("ZeroLength")]
    [DataRow("OddUtf16Offset")]
    [DataRow("PoolOverrun")]
    public async Task Find_WithCorruptNameEntry_ThrowsAndWritesDiagnostic(string damageKind)
    {
        var cancellationToken = TestContext.CancellationToken;
        var (index, nameId, blockPath, diagnostics) =
            await OpenWarmStartedWithDamagedTargetAsync(damageKind, cancellationToken);
        await using (index)
        {
            var targetPath = Path.Combine(TreeRoot, TargetName);

            var indexFailure = Assert.ThrowsExactly<InvalidDataException>(
                () => index.Find(targetPath, cancellationToken));
            AssertCorruptNameFailure(indexFailure, diagnostics, blockPath, nameId);

            var set = new FileIndexSet([index]);
            var setFailure = Assert.ThrowsExactly<InvalidDataException>(
                () => set.Find(targetPath, cancellationToken));
            AssertCorruptNameFailure(setFailure, diagnostics, blockPath, nameId);
        }
    }

    [TestMethod]
    [DataRow("ZeroLength", true)]
    [DataRow("ZeroLength", false)]
    [DataRow("OddUtf16Offset", true)]
    [DataRow("OddUtf16Offset", false)]
    [DataRow("PoolOverrun", true)]
    [DataRow("PoolOverrun", false)]
    public async Task ExactSearches_WithCorruptNameEntry_ThrowAndWriteDiagnostic(string damageKind, bool caseSensitive)
    {
        var cancellationToken = TestContext.CancellationToken;
        var (index, nameId, blockPath, diagnostics) =
            await OpenWarmStartedWithDamagedTargetAsync(damageKind, cancellationToken);
        await using (index)
        {
            var query = new SearchQuery(TargetName, NameMatchMode.Exact)
            {
                CaseSensitive = caseSensitive
            };

            var searchFailure = Assert.ThrowsExactly<InvalidDataException>(
                () => index.Search(query, cancellationToken));
            AssertCorruptNameFailure(searchFailure, diagnostics, blockPath, nameId);

            var enumerateFailure = Assert.ThrowsExactly<InvalidDataException>(
                () => index.Enumerate(query, cancellationToken).ToList());
            AssertCorruptNameFailure(enumerateFailure, diagnostics, blockPath, nameId);

            var enumerateRowsFailure = Assert.ThrowsExactly<InvalidDataException>(() =>
            {
                foreach (var _ in index.EnumerateRows(query, cancellationToken))
                {
                }
            });
            AssertCorruptNameFailure(enumerateRowsFailure, diagnostics, blockPath, nameId);

            var set = new FileIndexSet([index]);
            var exactNamesFailure = Assert.ThrowsExactly<InvalidDataException>(
                () => set.SearchExactNames([TargetName], new SearchQuery(null) { CaseSensitive = caseSensitive },
                    cancellationToken));
            AssertCorruptNameFailure(exactNamesFailure, diagnostics, blockPath, nameId);
        }
    }
}
