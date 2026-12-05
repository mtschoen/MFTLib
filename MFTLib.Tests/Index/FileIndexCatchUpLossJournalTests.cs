using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.FileIndexCatchUpLossTests;
using static MFTLib.Tests.TestSupport.CatchUpLossTestSupport;

namespace MFTLib.Tests.Index;

/// <summary>The catch-up loss case that reads and writes the process-wide journal override.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexCatchUpLossJournalTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    public async Task CatchUpLost_ScanCatchUpReportReplacesLiveWatchReport()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(letter => letter == new VolumeKey('T')
            ? new SyntheticJournalWindow(WatchHarness.JournalIdentifier, FirstUsn: 5000, NextUsn: 8000,
                AllocationDelta: 64, MaximumSize: 128L * 1024 * 1024)
            : null);
        using var harness = await WatchHarness.StartedAsync('T', Token);
        harness.HoldEveryRecovery();
        harness.Source.WatchFor('T').FailVolume(new IOException("T lost its checkpoint"));
        await harness.WaitForFaultAsync(WatchFaultKind.Volume, 'T');
        Assert.AreEqual(JournalCheckpointLossDetection.LiveWatch, harness.RootFor('T').Watch.CheckpointLoss?.DetectedDuring);

        harness.ScriptScans('T', Lost('T'), Held);
        await harness.IndexFor('T').RescanAsync(Token).WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreEqual(StandardCatchUpLoss('T'), harness.RootFor('T').Watch.CheckpointLoss);
    }
}
