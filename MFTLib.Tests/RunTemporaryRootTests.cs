using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public sealed class RunTemporaryRootTests
{
    [TestMethod]
    public void Leftovers_NamesGuardedFilesAndFoldersOnly()
    {
        using var root = new TempDirectory("guard");
        Directory.CreateDirectory(Path.Combine(root.Path, "mftlib-dump-left"));
        File.WriteAllText(Path.Combine(root.Path, "broker-process-block-left.bin"), "");
        File.WriteAllText(Path.Combine(root.Path, "unrelated.tmp"), "");

        Assert.AreSequenceEqual(["broker-process-block-left.bin", "mftlib-dump-left"],
            RunTemporaryRoot.Leftovers(root.Path));
    }

    [TestMethod]
    public void TemporaryEntries_AreCreatedUnderTheGuardedRoot()
    {
        using var directory = new TempDirectory();

        Assert.AreEqual(RunTemporaryRoot.Current, Path.GetDirectoryName(directory.Path));
    }
}
