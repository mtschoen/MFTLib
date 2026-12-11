using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The directory view fixture: volume T mapped to the tree root, with the block rows its cases index.</summary>
public abstract class FileIndexDirectoryViewTestBase : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    private protected const ulong JournalIdentifier = 7;

    private protected const uint SourceRow = 30;

    private protected static readonly VolumeKey VolumeT = new('T');

    private protected static readonly DateTime Moment = new(2026, 10, 14, 12, 0, 0, DateTimeKind.Utc);

    public TestContext TestContext { get; set; } = null!;

    protected override bool SeedDocuments => false;

    private protected string SourcePath => Path.Combine(TreeRoot, "src");

    private protected string OtherPath => Path.Combine(TreeRoot, "other");

    [TestInitialize]
    public void CreateDirectories()
    {
        MemoryTree.AddDirectory(SourcePath);
        MemoryTree.AddDirectory(OtherPath);
    }

    private protected static IEnumerable<SyntheticRow> Rows(bool includeSource = true)
    {
        yield return new SyntheticRow(5, ".", 5) { IsDirectory = true };
        if (includeSource)
        {
            yield return new SyntheticRow(SourceRow, "src", 5) { IsDirectory = true };
            yield return new SyntheticRow(31, "a.txt", SourceRow) { Size = 10 };
        }

        yield return new SyntheticRow(32, "other", 5) { IsDirectory = true };
        yield return new SyntheticRow(33, "b.txt", 32) { Size = 20 };
    }

    private protected FileIndexOptions Options(RootKey root, bool includeSource = true) =>
        Fixture.WithTree(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = root,
            Producer = ProducerSelection.Automatic,
            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            MftSource = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => Rows(includeSource))
            {
                JournalCursor = new SyntheticJournalCursor(JournalIdentifier, 4096),
                ScanTimestamp = Moment
            })
        }, UniqueVolumeSerial, volume: VolumeT, volumeRootDirectory: TreeRoot));

    private protected Task<FileIndex> OpenViewAsync(bool includeSource = true) =>
        FileIndex.OpenAsync(Options(RootKey.FromDirectory(SourcePath), includeSource), TestContext.CancellationToken);

    private protected static UsnJournalEntry Entry(ulong record, ulong parent, string name, UsnReason reason, long usn,
        FileAttributes attributes = FileAttributes.Normal) =>
        JournalEntries.Create(record, usn, name, reason, attributes, parent, timestampUtc: Moment);

    private protected static Task<IReadOnlyList<FileChange>> ApplyAsync(FileIndex index, params UsnJournalEntry[] entries) =>
        index.ApplyJournalEntriesAsync(entries, new UsnJournalCursor(JournalIdentifier, entries[^1].Usn + 1));
}
