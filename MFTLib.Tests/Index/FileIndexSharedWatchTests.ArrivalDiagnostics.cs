using System.Collections.Concurrent;
using System.ComponentModel;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

public sealed partial class FileIndexSharedWatchTests
{
    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(false, true)]
    public async Task ArrivalRegistrationRefused_ReachesEachAttachedViewsDiagnosticsOnce_Issue1776(bool disposeCreator, bool shareSink)
    {
        var watches = new ScriptedWatchSource { CatchUpOnStart = true };
        using var fixture = new SharedScanFixture(watches);
        var registration = new WatchHarness.CountingArrivalRegistration
        {
            Failure = new Win32Exception(31, "notifications refused")
        };
        var creatorLines = new ConcurrentQueue<string>();
        var survivorLines = new ConcurrentQueue<string>();
        Action<string> survivorSink = survivorLines.Enqueue;
        var creator = await FileIndex.OpenAsync(fixture.Options(fixture.Volume) with
        {
            VolumeArrivals = new VolumeArrivalSignal(registration.Register),
            Diagnostics = shareSink ? survivorSink : creatorLines.Enqueue
        }, TestContext.CancellationToken);
        try
        {
            await using var survivor = await FileIndex.OpenAsync(
                fixture.Options(RootKey.FromDirectory(fixture.SourcePath)) with { Diagnostics = survivorSink },
                TestContext.CancellationToken);
            await survivor.StartWatchingAsync(CancellationToken.None);
            if (disposeCreator)
            {
                await creator.DisposeAsync();
            }

            watches.Watches.Single().FailVolume(new IOException("synthetic volume failure"));
            await watches.WaitForStartAsync(fixture.Volume, 2, TestContext.CancellationToken);

            Assert.AreEqual(1, survivorLines.Count(IsArrivalRefusal), string.Join(Environment.NewLine, survivorLines));
            Assert.AreEqual(disposeCreator || shareSink ? 0 : 1, creatorLines.Count(IsArrivalRefusal),
                string.Join(Environment.NewLine, creatorLines));
            await survivor.WaitForCatchUpAsync(TestContext.CancellationToken);
            await survivor.StopWatchingAsync(CancellationToken.None);
        }
        finally
        {
            await creator.DisposeAsync();
        }
    }

    static bool IsArrivalRefusal(string line) =>
        line.Contains("volume arrival notifications are unavailable") && line.Contains("notifications refused");
}
