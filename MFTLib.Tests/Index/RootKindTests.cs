using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class RootKindTests
{
    [TestMethod]
    public void LiveVolume_IsTheOnlyKindThatIsWatchedAndMftBacked()
    {
        var kind = RootKind.LiveVolume;

        Assert.AreEqual(ProducerKind.Mft, kind.ProducerKind);
        Assert.IsTrue(kind.IsLiveVolume);
        Assert.IsFalse(kind.IsDump);
        Assert.IsTrue(kind.CanOpen);
        Assert.IsFalse(kind.IsCaseSensitive);
    }

    [TestMethod]
    public void DirectoryWalk_ReportsEnumerationAndIsNotALiveVolume()
    {
        var kind = RootKind.DirectoryWalk;

        Assert.AreEqual(ProducerKind.Enumeration, kind.ProducerKind);
        Assert.IsFalse(kind.IsLiveVolume);
        Assert.IsFalse(kind.IsDump);
        Assert.IsTrue(kind.CanOpen);
    }

    [TestMethod]
    public void Dump_ReportsMftRowsButIsNeitherOpenableNorALiveVolume()
    {
        var kind = RootKind.Dump;

        Assert.AreEqual(ProducerKind.Mft, kind.ProducerKind);
        Assert.IsFalse(kind.IsLiveVolume);
        Assert.IsTrue(kind.IsDump);
        Assert.IsFalse(kind.CanOpen);
        Assert.IsFalse(kind.IsCaseSensitive);
        Assert.AreEqual("\\/", kind.Separators.ToString());
    }

    [TestMethod]
    public void ForBlockHeader_ReadsAProducerKindWithoutNamingADump()
    {
        Assert.AreSame(RootKind.LiveVolume, RootKind.ForBlockHeader(ProducerKind.Mft));
        Assert.AreSame(RootKind.DirectoryWalk, RootKind.ForBlockHeader(ProducerKind.Enumeration));
    }

    [TestMethod]
    public void AsWalk_ResolvesToTheDirectoryWalkKindAndKeepsTheReason()
    {
        var resolved = new ResolvedRoot
        {
            Root = new VolumeKey('T'),
            RootDirectory = "T:\\",
            Kind = RootKind.LiveVolume
        };

        var walked = resolved.AsWalk(MftUnavailableReason.NoMftSource);

        Assert.AreSame(RootKind.DirectoryWalk, walked.Kind);
        Assert.AreEqual(MftUnavailableReason.NoMftSource, walked.MftUnavailable);
        Assert.AreSame(RootKind.LiveVolume, resolved.Kind);
    }
}
