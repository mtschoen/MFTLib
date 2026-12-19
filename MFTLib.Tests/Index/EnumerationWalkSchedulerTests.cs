using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class EnumerationWalkSchedulerTests
{
    [TestMethod]
    public void Take_WhenNoJobIsOutstanding_ThrowsInvalidOperationException()
    {
        var tree = MemoryDirectoryTree.CreateUnique();
        var reader = new EnumerationDirectoryReader(new EnumerationProducerOptions
        {
            DirectorySource = tree,
            RootDirectory = tree.RootPath,
            Root = new VolumeKey('T')
        });
        using var scheduler = new EnumerationWalkScheduler(reader, new VolumeKey('T'), maximumReaders: 2,
            new CancellationToken(canceled: true));

        var thrown = Assert.ThrowsExactly<InvalidOperationException>(() => scheduler.Take());

        Assert.AreEqual("No directory read is outstanding to take.", thrown.Message);
    }
}
