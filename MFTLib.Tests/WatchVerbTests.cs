using System.Text.RegularExpressions;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Watch;

namespace MFTLib.Tests;

// The Watch sample's index verbs over an in-process broker with scripted volumes: watch, rescan, journal and cache,
// plus the elevation report that touches no volume.
[TestClass]
[DoNotParallelize]
public sealed partial class WatchVerbTests : IDisposable
{
    static readonly SyntheticJournalCursor Armed = new(7, 1000);

    TempDirectory _tempDirectory = null!;
    string TemporaryDirectoryPath => _tempDirectory.Path;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize() => _tempDirectory = new TempDirectory("watchVerbs");

    public void Dispose()
    {
        UsnJournalSettingsQuery.Dependencies.ResetToDefaults();
        CacheDirectory.Hooks.ResetToDefaults();
        _tempDirectory.Dispose();
    }

    [TestMethod]
    public async Task Run_Watch_PrintsStateChangesAndEachChangeWithItsKind()
    {
        var created = new SyntheticJournalRecord
        {
            RecordNumber = 20,
            ParentRecordNumber = 5,
            Usn = 1200,
            FileName = "new.txt",
            Reason = SyntheticJournalReason.FileCreate | SyntheticJournalReason.Close
        };
        var changed = created with { Usn = 1201, Reason = SyntheticJournalReason.DataOverwrite | SyntheticJournalReason.Close };
        var renamed = changed with { Usn = 1202, FileName = "renamed.txt", Reason = SyntheticJournalReason.RenameNewName | SyntheticJournalReason.Close };
        await using var handle = BrokerTestHarness.StartInProcess(Volumes() with
        {
            WatchVolume = (_, _, cancellationToken) => ScriptedJournalStreams.OneBatchThenQuiet([created, changed, renamed], new SyntheticJournalCursor(7, 1500), cancellationToken)
        }, new FakeTimeProvider());
        var lines = new List<string>();
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new AutoAdvanceClock(TimeSpan.FromSeconds(30), seen.Task);
        var host = HostOver(line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }

            if (line.StartsWith("  Created: ", StringComparison.Ordinal))
            {
                seen.TrySetResult();
            }
        }, clock);

        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var cacheDir = Path.Combine(TemporaryDirectoryPath, "cache");
        var result = await host.RunThroughBrokerAsync(new WatchArguments(WatchVerb.Watch, [new VolumeKey('X')]) { CacheDirectory = cacheDir, Seconds = 30 }, session, TestContext.CancellationToken);

        Assert.AreEqual(0, result);
        Assert.Contains(line => line.StartsWith("  watch X: CaughtUp", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.Contains(line =>
            line.StartsWith("  Created: ", StringComparison.Ordinal) &&
            line.EndsWith(", root X, entry new.txt", StringComparison.Ordinal), lines,
            string.Join(Environment.NewLine, lines));
        Assert.Contains(line => line.StartsWith("  Modified: ", StringComparison.Ordinal) &&
            line.Contains("same file as the previous change", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.Contains(line => line.StartsWith("  Renamed: ", StringComparison.Ordinal) &&
            line.Contains("(was ", StringComparison.Ordinal) && line.Contains("same file as the previous change", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.Contains(line => line.StartsWith("Saw 3 changes in 30 seconds;", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.Contains("Broker: connected.", lines);
        Assert.Contains("  start X: Succeeded", lines, string.Join(Environment.NewLine, lines));
        Assert.Contains("  stop X: Succeeded", lines, string.Join(Environment.NewLine, lines));
        Assert.Contains($"Find resolved {TemporaryDirectoryPath} to {TemporaryDirectoryPath}", lines, string.Join(Environment.NewLine, lines));
        Assert.Contains("Search found 1 directories", lines, string.Join(Environment.NewLine, lines));
        Assert.Contains("EnumerateRows totalled 2 files, 4096 bytes", lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public async Task Run_Watch_WithBacklog_PrintsCatchUpPercentagesBeforeCaughtUp()
    {
        var first = new SyntheticJournalRecord
        {
            RecordNumber = 20,
            ParentRecordNumber = 5,
            Usn = 1100,
            FileName = "first.txt",
            Reason = SyntheticJournalReason.FileCreate | SyntheticJournalReason.Close
        };
        var second = new SyntheticJournalRecord
        {
            RecordNumber = 21,
            ParentRecordNumber = 5,
            Usn = 1400,
            FileName = "second.txt",
            Reason = SyntheticJournalReason.FileCreate | SyntheticJournalReason.Close
        };
        var cursorQueries = 0;
        await using var handle = BrokerTestHarness.StartInProcess(Volumes() with
        {
            QueryJournalCursor = _ => Interlocked.Increment(ref cursorQueries) <= 2
                ? Armed
                : new SyntheticJournalCursor(7, 1400),
            WatchVolume = (_, _, cancellationToken) => ScriptedJournalStreams.BatchesThenQuiet(
                [
                    ([first], new SyntheticJournalCursor(7, 1200)),
                    ([second], new SyntheticJournalCursor(7, 1500))
                ],
                cancellationToken)
        }, new FakeTimeProvider());
        var lines = new List<string>();
        var caughtUpSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new AutoAdvanceClock(TimeSpan.FromSeconds(30), caughtUpSeen.Task);
        var host = HostOver(line =>
        {
            lock (lines)
            {
                lines.Add(line);
            }

            if (line.StartsWith("  watch X: CaughtUp", StringComparison.Ordinal))
            {
                caughtUpSeen.TrySetResult();
            }
        }, clock);

        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var cacheDir = Path.Combine(TemporaryDirectoryPath, "cache");
        var result = await host.RunThroughBrokerAsync(
            new WatchArguments(WatchVerb.Watch, [new VolumeKey('X')]) { CacheDirectory = cacheDir, Seconds = 30 },
            session,
            TestContext.CancellationToken);

        var output = string.Join(Environment.NewLine, lines);
        Assert.AreEqual(0, result, output);
        var intermediateIndex = lines.FindIndex(line =>
            line.StartsWith("  watch X: CatchingUp ", StringComparison.Ordinal) &&
            line.EndsWith(", catch-up 50%", StringComparison.Ordinal));
        var terminalIndex = lines.FindIndex(line =>
            line.StartsWith("  watch X: CatchingUp ", StringComparison.Ordinal) &&
            line.EndsWith(", catch-up 100%", StringComparison.Ordinal));
        var caughtUpIndex = lines.FindIndex(line =>
            line.StartsWith("  watch X: CaughtUp", StringComparison.Ordinal) &&
            !line.Contains("catch-up", StringComparison.Ordinal));
        Assert.IsGreaterThanOrEqualTo(0, intermediateIndex, output);
        Assert.IsGreaterThan(intermediateIndex, terminalIndex, output);
        Assert.IsGreaterThan(terminalIndex, caughtUpIndex, output);
    }

    [TestMethod]
    public async Task Run_Rescan_ScansAgainAndReportsTheCacheState()
    {
        await using var handle = BrokerTestHarness.StartInProcess(Volumes(), new FakeTimeProvider());
        var lines = new List<string>();
        var host = HostOver(lines.Add);
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var cacheDir = Path.Combine(TemporaryDirectoryPath, "cache");

        var result = await host.RunThroughBrokerAsync(new WatchArguments(WatchVerb.Rescan, [new VolumeKey('X')]) { CacheDirectory = cacheDir }, session, TestContext.CancellationToken);

        Assert.AreEqual(0, result);
        Assert.AreEqual(2, lines.Count(line => line.StartsWith("Index holds ", StringComparison.Ordinal)), string.Join(Environment.NewLine, lines));
        Assert.Contains("=== Root X: done ===", lines);
        Assert.AreEqual(2, lines.Count(line => line.StartsWith("Cache X: block ", StringComparison.Ordinal)), string.Join(Environment.NewLine, lines));
        Assert.Contains(line => line.StartsWith("Watch: NotStarted v", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.Contains(line => line.Contains("recovery stopped False", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public async Task Run_RescanWhoseScanFails_PrintsTheFailureWithItsMessageAndExitsOne()
    {
        var scans = 0;
        var healthy = Volumes();
        await using var handle = BrokerTestHarness.StartInProcess(healthy with
        {
            ScanVolume = volume => ++scans == 1
                ? healthy.ScanVolume!(volume)
                : throw new IOException("the volume went away")
        }, new FakeTimeProvider());
        var lines = new List<string>();
        var host = HostOver(lines.Add);
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var cacheDir = Path.Combine(TemporaryDirectoryPath, "cache");

        var result = await host.RunThroughBrokerAsync(new WatchArguments(WatchVerb.Rescan, [new VolumeKey('X')]) { CacheDirectory = cacheDir }, session, TestContext.CancellationToken);

        var all = string.Join(Environment.NewLine, lines);
        Assert.AreEqual(1, result, all);
        Assert.Contains(line => line.StartsWith("  rescan X: Failed (", StringComparison.Ordinal) && line.Contains("the volume went away", StringComparison.Ordinal), lines, all);
        Assert.Contains("1 root operation(s) failed.", lines, all);
    }

    [TestMethod]
    public async Task Run_RescanAfterJournalRecreation_PrintsGrowthTargetRefusal()
    {
        await using (var handle = BrokerTestHarness.StartInProcess(Volumes(), new FakeTimeProvider()))
        {
            var sLaunch = Task.FromResult(handle);
            var s = BrokerTestHarness.CreateSession(_ => sLaunch);
            Assert.AreEqual(0, await HostOver(_ => { }).RunThroughBrokerAsync(new WatchArguments(WatchVerb.Rescan, [new VolumeKey('X')]) { CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache") }, s, TestContext.CancellationToken));
        }

        using var journal = JournalIsolation.OverrideJournalWindow(_ => new SyntheticJournalWindow(8, 0, 2000, 4096, 8192));
        await using var replacement = BrokerTestHarness.StartInProcess(Volumes(), new FakeTimeProvider());
        var lines = new List<string>();
        var replacementSessionLaunch = Task.FromResult(replacement);
        var replacementSession = BrokerTestHarness.CreateSession(_ => replacementSessionLaunch);

        Assert.AreEqual(0, await HostOver(lines.Add).RunThroughBrokerAsync(new WatchArguments(WatchVerb.Rescan, [new VolumeKey('X')]) { CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache") }, replacementSession, TestContext.CancellationToken));

        Assert.Contains("Journal growth target unavailable: CheckpointNotTrimmed", lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Run_ElevationStatus_ReportsTheProcessWithoutLaunchingAnything()
    {
        using var attended = new UnattendedEnvironmentScope(null);
        var lines = new List<string>();
        var host = new SampleHost(new LineCollectingWriter(lines), TextReader.Null, new FakeTimeProvider())
        {
            _isElevated = () => false,
            _canSelfElevate = () => true
        };

        var result = host.Run(["elevation-status"]);

        Assert.AreEqual(0, result);
        Assert.Contains($"Process: {Environment.ProcessPath}", lines);
        Assert.Contains("Elevated: False; can self-elevate: True; unattended: False", lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public async Task Run_CachedModes_UseTheSampleLocalApplicationDataRootForProductionAndInventory()
    {
        var root = SampleHost.CacheDirectoryFromLocalApplicationData(TemporaryDirectoryPath);
        Assert.AreEqual(Path.Combine(TemporaryDirectoryPath, "MFTLib.Sample.Watch", "cache"), root);

        await using var handle = BrokerTestHarness.StartInProcess(Volumes(), new FakeTimeProvider());
        var lines = new List<string>();
        var host = HostOver(lines.Add);
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        Assert.AreEqual(0, await host.RunThroughBrokerAsync(new WatchArguments(WatchVerb.Rescan, [new VolumeKey('X')]) { CacheDirectory = root }, session, TestContext.CancellationToken));
        lines.Clear();

        Assert.AreEqual(0, host.Run(["cache", "--clear", "--cache-directory", root]));

        Assert.IsTrue(Directory.Exists(root));
        Assert.Contains(line => line.StartsWith("X: ", StringComparison.Ordinal) && line.Contains(root, StringComparison.Ordinal), lines);
        Assert.Contains(line => line.Trim() == "X: Deleted", lines);

        var hostSource = string.Join("\n", new[]
        {
            "SampleProgram.Watch/SampleHost.Run.cs",
            "SampleProgram.Watch/SampleHost.Verbs.cs",
            "SampleProgram.Watch/SampleHost.Broker.cs"
        }.Select(RepositoryFiles.Read));
        Assert.AreEqual(1, CacheDirectoryFromLocalApplicationDataCallRegex().Count(hostSource),
            "Run resolves the cache root; cache and broker verbs consume that value.");
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" \t")]
    public void Run_CacheWithoutALocalApplicationDataDirectory_RequiresAnExplicitDirectory(string? localApplicationDataDirectory)
    {
        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            SampleHost.CacheDirectoryFromLocalApplicationData(localApplicationDataDirectory));
        Assert.IsTrue(exception.Message.Contains("--cache-directory", StringComparison.Ordinal));
    }

    [TestMethod]
    public void SampleCacheDirectory_FromSuppliedLocalApplicationData_IsPure()
    {
        var localApplicationDataDirectory = Path.Combine(TemporaryDirectoryPath, "absent-local-application-data");

        Assert.AreEqual(
            Path.Combine(localApplicationDataDirectory, "MFTLib.Sample.Watch", "cache"),
            SampleHost.CacheDirectoryFromLocalApplicationData(localApplicationDataDirectory));
        Assert.IsFalse(Directory.Exists(localApplicationDataDirectory));
    }

    // The run is attended and unelevated, so the heads-up dialog precedes the broker launch.
    // A drive root maps to its own letter; a directory root (its text starts with a drive letter of the host) maps to
    // synthetic volume X, rooted at the temporary directory that holds it.
    FileIndexOptions FixtureOptions(FileIndexOptions options) =>
        SyntheticVolumeFacts.Apply(options, 4242,
            volume: options.Root!.Value.IsVolume ? new VolumeKey(options.Root!.Value.ToString()[0]) : new VolumeKey('X'),
            volumeRootDirectory: TemporaryDirectoryPath);

    SampleHost HostOver(Action<string> writeLine, TimeProvider? timeProvider = null)
    {
        var host = new SampleHost(new LineCollectingWriter([], writeLine), TextReader.Null, timeProvider ?? new FakeTimeProvider(), prepareOptions: FixtureOptions)
        {
            _isElevated = () => false
        };
        WatchNoticeSupport.AcknowledgeDeliberately(host);
        return host;
    }

    static ScriptedBrokerVolumes Volumes()
    {
        return new ScriptedBrokerVolumes
        {
            QueryJournalCursor = _ => Armed,
            ScanVolume = _ =>
            [
                [
                    new SyntheticScanRecord { RecordNumber = 5, ParentRecordNumber = 5, FileName = ".", IsDirectory = true },
                    new SyntheticScanRecord { RecordNumber = 6, ParentRecordNumber = 5, FileName = "file.txt", Size = 4096 }
                ]
            ]
        };
    }

    [GeneratedRegex(@"\bCacheDirectoryFromLocalApplicationData\(localApplicationDataDirectory\)")]
    private static partial Regex CacheDirectoryFromLocalApplicationDataCallRegex();
}
