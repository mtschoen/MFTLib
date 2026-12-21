using System.ComponentModel;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerSessionTests
{
    [TestMethod]
    public async Task ElevatedLauncher_RelaunchesAfterTheUacPromptIsDeclinedAndNeverCachesTheDecline()
    {
        var prompts = 0;
        BrokerLauncher.Dependencies._elevationProvider = new DefaultElevationProvider(new ElevationSeams
        {
            IsWindows = () => true,
            GetProcessPath = () => "C:/app/MyApp.exe",
            IsUserInteractive = () => true
        });
        BrokerLauncher.Dependencies._getProcessPath = () => @"C:\app\MyApp.exe";
        BrokerLauncher.Dependencies._startProcess = _ =>
        {
            Interlocked.Increment(ref prompts);
            throw new Win32Exception(1223);
        };
        // The default constructor's launcher, without the named block sections only Windows supports.
        await using var session = new BrokerSession(BrokerLauncher.StartElevated, null, NoScanBlockSections.Factory);

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 2, AllocationDelta = 1 }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 2, AllocationDelta = 1 }, CancellationToken.None));

        Assert.Contains("UAC prompt was declined", first.Message);
        Assert.AreEqual(2, prompts);
        Assert.IsFalse(session.Ended.IsCompleted);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LauncherConstructor_DeclinedLaunchRaisesConnectingAgainOnEveryAttempt(bool withTimeout)
    {
        var commandLines = new List<string>();
        var connecting = 0;
        await using var session = withTimeout
            ? new BrokerSession(Decline, TimeSpan.FromSeconds(5), NoScanBlockSections.Factory)
            : new BrokerSession(Decline, null, NoScanBlockSections.Factory);
        session.Connecting += () => Interlocked.Increment(ref connecting);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 2, AllocationDelta = 1 }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 2, AllocationDelta = 1 }, CancellationToken.None));

        Assert.HasCount(2, commandLines);
        Assert.StartsWith("--broker --pipe ", commandLines[0]);
        Assert.AreEqual(2, connecting);
        return;

        bool Decline(string brokerArguments)
        {
            commandLines.Add(brokerArguments);
            return false;
        }
    }

    [TestMethod]
    public async Task LauncherConstructor_PassesTheConnectTimeoutToTheLaunch()
    {
        await using var session = new BrokerSession(_ => true, TimeSpan.FromSeconds(-5), NoScanBlockSections.Factory);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            session.GrowUsnJournalAsync('C', new UsnJournalSettings { MaximumSize = 2, AllocationDelta = 1 }, CancellationToken.None));
    }

    [TestMethod]
    public void Constructors_RejectNullLaunchers()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new BrokerSession(null!, null, NoScanBlockSections.Factory));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            BrokerTestHarness.CreateSession(null!));
    }
}
