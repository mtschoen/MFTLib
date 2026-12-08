using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Tree fixture seeded with documents and pictures for query parity and row-view tests.
/// </summary>
public sealed class TwoRootQueryFixture : IDisposable
{
    readonly IndexTreeFixture _fixture = new(seedDocuments: false, memoryTree: true);
    FileIndex? _first;
    FileIndex? _second;

    public string FirstRoot => Path.Combine(_fixture.TreeRoot, "first");

    public string SecondRoot => Path.Combine(_fixture.TreeRoot, "second");

    public async Task<FileIndex> OpenAsync()
    {
        SeedRoot();
        return await FileIndex.OpenAsync(_fixture.Options().WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), FirstRoot, 1, ProducerKind.Enumeration)), CancellationToken.None);
    }

    public async Task<FileIndex> OpenSecondAsync()
    {
        SeedRoot();
        return await FileIndex.OpenAsync(_fixture.Options().WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('U'), SecondRoot, 2, ProducerKind.Enumeration)), CancellationToken.None);
    }

    public async Task<FileIndexSet> OpenSetAsync()
    {
        _first = await OpenAsync();
        _second = await OpenSecondAsync();
        return new FileIndexSet([_first, _second]);
    }

    void SeedRoot()
    {
        _fixture.Tree.AddDirectory(Path.Combine(FirstRoot, "Documents"));
        _fixture.Tree.AddDirectory(Path.Combine(FirstRoot, "Pictures"));
        _fixture.Tree.AddDirectory(Path.Combine(SecondRoot, "Pictures"));
        _fixture.Tree.AddFile(Path.Combine(FirstRoot, "Documents", "readme.md"), length: 5);
        _fixture.Tree.AddFile(Path.Combine(FirstRoot, "Documents", "report.pdf"), length: 100);
        _fixture.Tree.AddFile(Path.Combine(FirstRoot, "Pictures", "holiday.jpg"), length: 5000);
        _fixture.Tree.AddFile(Path.Combine(FirstRoot, "Pictures", "readme.md"), length: 5);
        _fixture.Tree.AddFile(Path.Combine(SecondRoot, "notes.md"), length: 300);
        _fixture.Tree.AddFile(Path.Combine(SecondRoot, "Pictures", "readme.md"), length: 5);
    }

    public void Dispose()
    {
        _first?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _second?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _fixture.Dispose();
    }
}
