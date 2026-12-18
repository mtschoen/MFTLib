using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
// Sets DirectoryPathPolicy._caseSensitiveOverride, a process-wide static other classes read.
[DoNotParallelize]
public sealed class DirectoryWalkOptionsTests
{
    [TestCleanup]
    public void Cleanup() => DirectoryPathPolicy._caseSensitiveOverride = null;

    [TestMethod]
    public void PathsWithin_ForAVolumeWalkedFromItsRootDirectory_KeepsEveryPrunedPathUnderIt()
    {
        var volumeRoot = Path.GetPathRoot(Path.GetTempPath())!;
        var inside = Path.Combine(volumeRoot, "Pruned", "Cache");
        var walk = DirectoryWalkOptions.Admit(new DirectoryWalkOptions { PrunedDirectoryPaths = [inside] });

        var within = walk.PathsWithin(new VolumeKey('T'), volumeRoot);

        Assert.AreSequenceEqual(new[] { DirectoryWalkOptions.NormalizePath(inside) }, within);
    }

    [TestMethod]
    [DataRow(true, 0)]
    [DataRow(false, 1)]
    public void PathsWithin_ForARootSpelledInAnotherCase_FollowsTheDirectoryPathPolicy(bool caseSensitive, int expected)
    {
        DirectoryPathPolicy._caseSensitiveOverride = caseSensitive;
        var parent = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "Parent");
        var walk = DirectoryWalkOptions.Admit(new DirectoryWalkOptions
        {
            PrunedDirectoryPaths = [Path.Combine(parent, "Pruned")]
        });

        var within = walk.PathsWithin(RootKey.FromDirectory(parent.ToUpperInvariant()), parent);

        Assert.HasCount(expected, within);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void ScanShape_ForPrunedNamesDifferingOnlyInCase_FollowsTheDirectoryPathPolicy(
        bool caseSensitive, bool expectEqual)
    {
        DirectoryPathPolicy._caseSensitiveOverride = caseSensitive;
        var root = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "Root");
        var key = RootKey.FromDirectory(root);
        var lower = DirectoryWalkOptions.Admit(new DirectoryWalkOptions
        {
            PrunedDirectoryNames = ["build"],
            PrunedDirectoryPaths = [Path.Combine(root, "cache")]
        });
        var upper = DirectoryWalkOptions.Admit(new DirectoryWalkOptions
        {
            PrunedDirectoryNames = ["BUILD"],
            PrunedDirectoryPaths = [Path.Combine(root, "CACHE")]
        });

        var first = ScanShape.ForEnumeration(lower, key, root);
        var second = ScanShape.ForEnumeration(upper, key, root);

        Assert.AreEqual(expectEqual, first == second);
    }
}
