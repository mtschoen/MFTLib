using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A cached walk block whose stored root differs from the resolved root only in letter case is adopted when
///     <see cref="DirectoryPathPolicy" /> compares directory paths case-insensitively and discarded when it does not.
/// </summary>
[TestClass]
// Sets DirectoryPathPolicy._caseSensitiveOverride, a process-wide static other classes read.
[DoNotParallelize]
public sealed class FileIndexWarmStartCaseTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestCleanup]
    public void Cleanup() => DirectoryPathPolicy._caseSensitiveOverride = null;

    [TestMethod]
    [DataRow(true, true)]
    [DataRow(false, false)]
    public async Task WarmStart_ComparesTheCachedRootNameWithTheDirectoryPathPolicy(bool caseSensitive, bool discarded)
    {
        DirectoryPathPolicy._caseSensitiveOverride = caseSensitive;
        using var temp = new TempDirectory("mftlib-warm-case");
        using var cache = new MemoryCacheDirectory(new FakeTimeProvider());
        var root = Path.Combine(temp.Path, "Target");
        Directory.CreateDirectory(root);
        var diagnostics = new List<string>();
        FileIndexOptions Options() => cache.Apply(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(root),
            Producer = ProducerSelection.WalkOnly,
            CacheMode = CacheMode.Persistent,
            BlockStore = MemoryBlockDirectory.Anonymous,
            Diagnostics = diagnostics.Add
        });

        await using (await FileIndex.OpenAsync(Options(), Token))
        {
        }

        var status = cache.InspectCached().Single();
        var recased = Path.Combine(temp.Path, "TARGET");
        SyntheticBlock.WriteCached(cache, RootKey.FromDirectory(root), status.File.VolumeSerial,
            new SyntheticBlockOptions { ProducerKind = ProducerKind.Enumeration, RootRow = 0 },
            [new SyntheticRow(0, recased, 0) { IsDirectory = true }]);
        diagnostics.Clear();

        await using var reopened = await FileIndex.OpenAsync(Options(), Token);

        Assert.AreEqual(discarded, diagnostics.Any(message =>
            message.Contains(nameof(BlockValidationResult.WrongRootDirectory), StringComparison.Ordinal)));
    }
}
