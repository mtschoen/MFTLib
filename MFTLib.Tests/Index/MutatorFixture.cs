using MFTLib.Index;

namespace MFTLib.Tests.Index;

/// <summary>
///     Wraps a <see cref="SyntheticBlockBuilder.MftShaped" /> block in a
///     <see cref="RootBlock" />/<see cref="BlockWriter" /> pair so a test can apply journal
///     entries directly through a <see cref="JournalMutator" /> without repeating the setup.
/// </summary>
sealed class MutatorFixture : IAsyncDisposable
{
    readonly SyntheticBlockBuilder _builder;
    readonly JournalMutator _mutator;
    long _nextUsn = 1000;

    public MutatorFixture()
    {
        _builder = SyntheticBlockBuilder.MftShaped();
        var block = _builder.OpenForWriting();
        var rootBlock = new RootBlock(new VolumeKey(_builder.Drive), block,
            rootDirectoryPath: TestRootDirectory.For(_builder.Drive));
        Snapshot = [rootBlock];
        _mutator = new JournalMutator(new BlockWriter(block));
    }

    public DateTime Timestamp { get; } = new(2026, 9, 2, 6, 0, 0, DateTimeKind.Utc);
    public BlockFile Block => _mutator.Writer.Block;
    public RootBlock[] Snapshot { get; }

    public IReadOnlyList<FileChange> Apply(IReadOnlyList<UsnJournalEntry> entries)
    {
        return _mutator.ApplyWhole(Snapshot[0], entries, journalIdentifier: 7, _nextUsn++);
    }

    /// <summary>Applies <paramref name="entries" /> until the first record the block refuses.</summary>
    public JournalApplyResult ApplyUntilRefusal(IReadOnlyList<UsnJournalEntry> entries)
    {
        return _mutator.ApplyUntilRefusal(Snapshot[0], entries, 0, cursor: new UsnJournalCursor(7, _nextUsn++));
    }

    public async ValueTask DisposeAsync()
    {
        await Snapshot.ReleaseNowAsync();
        _builder.Dispose();
    }
}
