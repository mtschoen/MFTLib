using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Watch;

namespace MFTLib.Tests;

public sealed partial class WatchVerbTests
{
    [TestMethod]
    public async Task Run_WatchOpenCatchUpFails_PrintsTheFailureInTheCachedWatchDetail()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(7, 5000, 9000, 4096, 32768));
        await using var handle = BrokerTestHarness.StartInProcess(Volumes() with
        {
            ReadJournal = (_, _, _) => throw new IOException("catch-up read failed")
        }, new FakeTimeProvider());
        var lines = new List<string>();
        var host = HostOver(line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }
        }, new AutoAdvanceClock(TimeSpan.FromSeconds(30)));
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);

        var result = await host.RunThroughBrokerAsync(new WatchArguments(WatchVerb.Watch, [new VolumeKey('X')])
        {
            CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache"),
            Seconds = 30
        }, session, TestContext.CancellationToken);

        var all = string.Join(Environment.NewLine, lines);
        Assert.AreEqual(1, result, all);
        Assert.Contains("Watch: Faulted", all);
        Assert.Contains("denied subtrees 0; Root X: 3 scans in a row lost their journal catch-up", all);
    }

    [TestMethod]
    public async Task Run_Journal_OnAVolumeWithoutALetteredVolume_ReportsNoUsnJournal()
    {
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken);
        var lines = new List<string>();
        var host = new SampleHost(
            new LineCollectingWriter(lines),
            TextReader.Null,
            new FakeTimeProvider(),
            prepareOptions: options => options with
            {
                VolumeFacts = (_, _) => new VolumeFacts(true, null, TemporaryDirectoryPath, 0, true, DriveType.Unknown, null)
            });
        var session = new BrokerSession(harness.ConnectAsync);
        var arguments = new WatchArguments(WatchVerb.Journal, [new VolumeKey('X')])
        {
            CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache")
        };

        var result = await host.RunThroughBrokerAsync(arguments, session, TestContext.CancellationToken);

        var all = string.Join(Environment.NewLine, lines);
        Assert.AreEqual(1, result, all);
        Assert.Contains("Error on root X: Root X has no USN journal.", lines, all);
    }
}
