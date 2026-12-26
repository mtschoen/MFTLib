using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>The hold probe must see a file this process has open, or every release assertion built on it passes vacuously.</summary>
[TestClass]
public sealed class BlockFileHoldAssertionsTests
{
    [TestMethod]
    public void AssertNotHeld_FailsWhileTheFileIsOpenAndPassesOnceItIsClosed()
    {
        using var temp = new TempDirectory("mftlib-hold-probe");
        var path = Path.Combine(temp.Path, "block.mlix");
        using (new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.ThrowsExactly<AssertFailedException>(() => BlockFileHoldAssertions.AssertNotHeld(path));
        }

        BlockFileHoldAssertions.AssertNotHeld(path);
    }
}
