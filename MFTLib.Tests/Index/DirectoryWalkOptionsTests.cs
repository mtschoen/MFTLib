using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class DirectoryWalkOptionsTests
{
    [TestMethod]
    public void PathsWithin_ForAVolumeWalkedFromItsRootDirectory_KeepsEveryPrunedPathUnderIt()
    {
        var volumeRoot = Path.GetPathRoot(Path.GetTempPath())!;
        var inside = Path.Combine(volumeRoot, "Pruned", "Cache");
        var walk = DirectoryWalkOptions.Admit(new DirectoryWalkOptions { PrunedDirectoryPaths = [inside] });

        var within = walk.PathsWithin(new VolumeKey('T'), volumeRoot);

        Assert.AreSequenceEqual(new[] { DirectoryWalkOptions.NormalizePath(inside) }, within);
    }
}
