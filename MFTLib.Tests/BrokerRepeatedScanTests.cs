using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public sealed class BrokerRepeatedScanTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(true, DisplayName = "uncached blocks")]
    [DataRow(false, DisplayName = "cached blocks")]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task OneSession_ThreeNamedSectionScans_CompleteWithReadableRows(bool deleteOnClose)
    {
        using var directory = new TempDirectory("mftlib-repeated-broker");
        var armed = new UsnJournalCursor(7, 1000);
        var host = BrokerHostFactory.Create(new()
        {
            QueryCursor = _ => armed,
            ScanVolume = (_, _, _, _, _, _) =>
                [[BrokerHostFactory.Record(5, ".", 3), BrokerHostFactory.Record(20, "file.txt")]]
        });
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: new RealBlockSectionWriter(new FakeTimeProvider()));

        for (var iteration = 0; iteration < 3; iteration++)
        {
            var sectionName = NamedBlockSection.BuildSectionName('T');
            var path = Path.Combine(directory.Path, $"block-{iteration}.bin");
            var (block, lifetime) = NamedBlockSection.Create(
                TestBlocks.Options(path, ProducerKind.Mft, 128, 1024, rootRow: 5,
                    deleteOnClose: deleteOnClose), sectionName);
            using (block)
            using (lifetime)
            {
                var pipe = await harness.OpenChannelAsync('T');
                await HostChannelHarness.WriteFrameAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, frame: new ArmAndScanFrame(sectionName, IncludeFreed: false, DeleteOnClose: false, ExpectedVolumeSerial: 0));
                var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

                var cursorFrame = (CursorFrame)frames[0];
                Assert.AreEqual(armed, cursorFrame.Cursor);
                var lastDetail = frames[^1] is ErrorFrame err ? err.Message : frames[^1].Kind.ToString();
                Assert.AreEqual(BrokerFrameKind.ScanReady, frames[^2].Kind, $"Scan {iteration}: {lastDetail}");
                Assert.AreEqual(BrokerFrameKind.ScanCompleted, frames[^1].Kind, $"Scan {iteration}: {lastDetail}");
                Assert.IsFalse(block.Header.IsComplete, "the host leaves a flushed block for the client to mark");
                block.CommitAndMarkComplete();
                var published = block.Header;
                Assert.IsNull(BlockHeader.ValidateSection(in published, block.Length));
                Assert.IsTrue(block.TryAdoptPublishedCursors(published));
                Assert.AreEqual(2u, block.Header.LiveRowCount);
                Assert.AreEqual("file.txt", NamePool.ReadRowName(block, 20).ToString());
            }
        }

        Assert.IsFalse(harness.Serve.IsCompleted, "All three scans leave the control session alive.");
    }
}
