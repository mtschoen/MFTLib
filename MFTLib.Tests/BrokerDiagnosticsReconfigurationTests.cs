using System.Collections.Concurrent;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The diagnostics configuration is process-global, so the class runs serially and restores the defaults.
[TestClass]
[DoNotParallelize]
public class BrokerDiagnosticsReconfigurationTests
{
    string? _previousOptIn;

    [TestInitialize]
    public void Initialize()
    {
        _previousOptIn = Environment.GetEnvironmentVariable("MFTLIB_BROKER_DIAG");
        BrokerDiagnostics.Dependencies.ResetToDefaults();
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", "1");
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", _previousOptIn);
        await BrokerDiagnosticsTestSupport.DrainAsync();
        BrokerDiagnostics.Dependencies.ResetToDefaults();
    }

    [TestMethod]
    public async Task Enable_WhileLinesAreQueued_AppendsEachLineToTheFileOfItsRoleTag_Issue1778()
    {
        var gate = new TestGate();
        var appended = new ConcurrentQueue<(string Path, string Line)>();
        BrokerDiagnostics.Dependencies.AppendToFile = (path, line) =>
        {
            gate.MarkEntered();
            gate.WaitForRelease(TestContext.CancellationToken);
            appended.Enqueue((path, line));
        };
        var clientPath = BrokerDiagnostics.LogPath;
        using var directory = new TempDirectory("broker-diagnostics");
        try
        {
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "appending");
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "queued");
            BrokerDiagnostics.Enable("ui", directory.Path);
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "reconfigured");
        }
        finally
        {
            gate.Release();
        }

        // A line queued without a destination goes to the current one.
        Assert.IsTrue(BrokerDiagnostics.Dependencies.Writer?.TryEnqueue("untagged"));
        await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        var interfacePath = Path.Combine(directory.Path, "broker-diagnostics.ui.log");
        var lines = appended.ToArray();
        Assert.AreSequenceEqual(new[] { clientPath, clientPath, interfacePath, interfacePath }, lines.Select(line => line.Path).ToArray());
        Assert.Contains("[client:", lines[0].Line);
        Assert.Contains("[client:", lines[1].Line);
        Assert.Contains("[ui:", lines[2].Line);
    }

    public TestContext TestContext { get; set; } = null!;
}
