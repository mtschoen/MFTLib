using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Watch;

namespace MFTLib.Tests;

// The journal verb: growing the journal and reporting its settings through the broker.
public sealed partial class WatchVerbTests
{
    [TestMethod]
    [DataRow(false, UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended, 8000L)]
    [DataRow(true, UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride, 9000L)]
    [DataRow(false, UsnJournalGrowthOutcome.Unchanged, 4096L)]
    public async Task Run_JournalWithBothSizes_GrowsTheJournalThroughTheBroker(
        bool allowAboveMaximumRecommendedSize,
        UsnJournalGrowthOutcome expectedOutcome,
        long expectedMaximumSize)
    {
        var capturedOverride = false;
        await using var handle = BrokerTestHarness.StartInProcess(Volumes() with
        {
            GrowUsnJournal = (_, target, overrideCap) =>
            {
                capturedOverride = overrideCap;
                return new UsnJournalGrowthResult
                {
                    Outcome = expectedOutcome,
                    RequestedMaximumSize = target.MaximumSize,
                    MaximumRecommendedSize = 8000,
                    JournalSettings = target with { MaximumSize = expectedMaximumSize }
                };
            }
        }, new FakeTimeProvider());
        var lines = new List<string>();
        var host = HostOver(lines.Add);
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var cacheDir = Path.Combine(TemporaryDirectoryPath, "cache");

        var result = await host.RunThroughBrokerAsync(
            new WatchArguments(WatchVerb.Journal, [new VolumeKey('X')])
            {
                CacheDirectory = cacheDir,
                MaximumSize = 9000,
                AllocationDelta = 4096,
                AllowAboveMaximumRecommendedSize = allowAboveMaximumRecommendedSize
            },
            session,
            CancellationToken.None);

        Assert.AreEqual(0, result);
        Assert.AreEqual(allowAboveMaximumRecommendedSize, capturedOverride);
        Assert.Contains(
            $"Journal X: {expectedOutcome}, requested 9000, maximum recommended 8000, maximum size {expectedMaximumSize}, allocation delta 4096",
            lines,
            string.Join(Environment.NewLine, lines));
    }

    // A directory root read from the MFT is a view of its volume's block: the journal verb must reach that volume's
    // journal, both to grow it and to read its settings.
    static ScriptedBrokerVolumes DirectoryViewVolumes() => Volumes() with
    {
        ScanVolume = _ =>
        [
            [
                new SyntheticScanRecord { RecordNumber = 5, ParentRecordNumber = 5, FileName = ".", IsDirectory = true },
                new SyntheticScanRecord { RecordNumber = 7, ParentRecordNumber = 5, FileName = "sub", IsDirectory = true },
                new SyntheticScanRecord { RecordNumber = 8, ParentRecordNumber = 7, FileName = "file.txt", Size = 4096 }
            ]
        ],
        GrowUsnJournal = (_, target, _) => new UsnJournalGrowthResult
        {
            Outcome = UsnJournalGrowthOutcome.GrewAsRequested,
            RequestedMaximumSize = target.MaximumSize,
            MaximumRecommendedSize = 16000,
            JournalSettings = target
        }
    };

    [TestMethod]
    public async Task Run_JournalGrowthOnADirectoryRoot_GrowsTheJournalOfItsVolume()
    {
        await using var handle = BrokerTestHarness.StartInProcess(DirectoryViewVolumes(), new FakeTimeProvider());
        var lines = new List<string>();
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var directory = Directory.CreateDirectory(Path.Combine(TemporaryDirectoryPath, "sub")).FullName;
        var arguments = new WatchArguments(WatchVerb.Journal, [RootKey.FromDirectory(directory)])
        {
            CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache"),
            MaximumSize = 9000,
            AllocationDelta = 4096
        };

        var result = await HostOver(lines.Add).RunThroughBrokerAsync(arguments, session, TestContext.CancellationToken);

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        Assert.Contains(
            "Journal X: GrewAsRequested, requested 9000, maximum recommended 16000, maximum size 9000, allocation delta 4096",
            lines,
            string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    [OSCondition(ConditionMode.Include, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task Run_JournalSettingsOfADirectoryRoot_ReportTheJournalOfItsVolume()
    {
        UsnJournalSettingsQuery.Dependencies._queryOverride =
            volume => volume == 'X' ? new UsnJournalSettings { MaximumSize = 8000, AllocationDelta = 2000 } : throw new IOException($"Unexpected volume {volume}");
        await using var handle = BrokerTestHarness.StartInProcess(DirectoryViewVolumes(), new FakeTimeProvider());
        var lines = new List<string>();
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var directory = Directory.CreateDirectory(Path.Combine(TemporaryDirectoryPath, "sub")).FullName;
        var arguments = new WatchArguments(WatchVerb.Journal, [RootKey.FromDirectory(directory)])
        {
            CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache")
        };

        var result = await HostOver(lines.Add).RunThroughBrokerAsync(arguments, session, TestContext.CancellationToken);

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        Assert.Contains("Journal X: maximum size 8000, allocation delta 2000", lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    [OSCondition(ConditionMode.Include, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Run_JournalWithMaximumRecommended_ReportsCurrentSettingsAndRecommendedCap()
    {
        UsnJournalSettingsQuery.Dependencies._queryOverride =
            volume => volume == 'C' ? new UsnJournalSettings { MaximumSize = 8000, AllocationDelta = 2000 } : throw new IOException($"Unexpected volume {volume}");
        await using var handle = BrokerTestHarness.StartInProcess(Volumes(), new FakeTimeProvider());
        var lines = new List<string>();
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var arguments = new WatchArguments(WatchVerb.Journal, [new VolumeKey('C')])
        {
            CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache"),
            MaximumRecommended = true
        };

        var result = await HostOver(lines.Add).RunThroughBrokerAsync(arguments, session, TestContext.CancellationToken);

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        var expectedCap = UsnJournalSettings.QueryMaximumRecommendedSize('C');
        Assert.IsGreaterThan(0L, expectedCap);
        Assert.Contains(
            $"Journal C: maximum size 8000, allocation delta 2000, maximum recommended {expectedCap}",
            lines,
            string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public async Task Run_Journal_OnAWalkedDirectory_ReportsThatItHasNoJournal()
    {
        await using var handle = BrokerTestHarness.StartInProcess(DirectoryViewVolumes(), new FakeTimeProvider());
        var lines = new List<string>();
        var sessionLaunch = Task.FromResult(handle);
        var session = BrokerTestHarness.CreateSession(_ => sessionLaunch);
        var directory = Directory.CreateDirectory(Path.Combine(TemporaryDirectoryPath, "sub")).FullName;
        var arguments = new WatchArguments(WatchVerb.Journal, [RootKey.FromDirectory(directory)])
        {
            CacheDirectory = Path.Combine(TemporaryDirectoryPath, "cache"),
            MaximumSize = 9000,
            AllocationDelta = 4096,
            Producer = ProducerSelection.WalkOnly
        };

        await HostOver(lines.Add).RunThroughBrokerAsync(arguments, session, TestContext.CancellationToken);

        Assert.Contains(line => line.Contains("with no USN journal", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
    }
}
