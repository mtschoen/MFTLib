using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public sealed class TestBlockSectionsTests
{
    [TestMethod]
    public void Target_StoreStampsAKeptBlockWithTheFixedEpoch()
    {
        var target = TestBlockSections.Target();
        var directory = Path.GetDirectoryName(target.BlockPath)!;

        try
        {
            using var block = BlockFile.Create(new BlockFileCreateOptions
            {
                Path = target.BlockPath,
                Root = new VolumeKey('C'),
                VolumeSerial = target.VolumeSerial,
                ProducerKind = ProducerKind.Mft,
                SlotCapacity = 64,
                NameEntryCapacity = 64,
                NamePoolCapacity = 4096,
                DeltaCapacity = BlockLayout.ComputeDeltaCapacity(64),
                Store = target.Store,
                DeleteOnClose = false
            });

            var kept = target.Store.EnumerateEntries(directory, Path.GetFileName(target.BlockPath)).Single();

            Assert.AreEqual(DateTime.UnixEpoch, kept.LastWriteTimeUtc);
        }
        finally
        {
            target.Store.Delete(target.BlockPath);
        }
    }
}
