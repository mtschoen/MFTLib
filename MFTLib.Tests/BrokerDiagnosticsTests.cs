using System.Text.RegularExpressions;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
[DoNotParallelize]
public sealed partial class BrokerDiagnosticsTests : IDisposable
{
    TempDirectory _rootOwner = null!;
    string _temporaryRoot = null!;

    [TestInitialize]
    public void Setup()
    {
        _rootOwner = new TempDirectory("BrokerDiagTests");
        _temporaryRoot = _rootOwner.Path;
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", null);
        await BrokerDiagnosticsTestSupport.DrainAsync();
        BrokerDiagnostics.Dependencies.ResetToDefaults();
        _rootOwner.Dispose();
    }

    public void Dispose() => _rootOwner.Dispose();

    [TestMethod]
    public async Task IsolationReset_RestoresTheDefaultDiagnosticsState()
    {
        var lines = new List<string>();
        var writer = new BrokerDiagnosticsWriter(lines.Add);
        try
        {
            BrokerDiagnostics.Dependencies.InstallWriter(writer);
            BrokerDiagnostics.Enable("test", _temporaryRoot);
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "before-reset");
            await writer.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
            BrokerDiagnosticsIsolation.Reset();
            Assert.IsFalse(BrokerDiagnostics.Enabled);
            Assert.AreEqual(Path.Combine(Path.GetTempPath(), "broker-diagnostics.client.log"), BrokerDiagnostics.LogPath);
            Assert.IsFalse(writer.TryEnqueue("after-reset"));
            Assert.HasCount(1, lines);
            Assert.EndsWith(":control]  before-reset", lines[0]);
        }
        finally
        {
            writer.Complete();
            await writer.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Log_WhenEnabled_AppendsTimestampedLine(bool viaIsolation)
    {
        BrokerDiagnostics.Enable("client", _temporaryRoot);
        var message = viaIsolation ? "isolation-forwarded" : "cold-scan-broker-ok";
        if (viaIsolation)
        {
            BrokerDiagnosticsIsolation.Log(BrokerDiagnostics.ControlChannel, message);
            await BrokerDiagnosticsIsolation.FlushAsync(CancellationToken.None);
        }
        else
        {
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, message);
            await BrokerDiagnostics.FlushAsync(CancellationToken.None);
        }

        var path = Path.Combine(_temporaryRoot, "broker-diagnostics.client.log");
        Assert.IsTrue(File.Exists(path));
        Assert.Contains(message, await File.ReadAllTextAsync(path, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Log_EnvironmentOptIn_UsesDefaultDirectoryAndClientRole()
    {
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", "1");
        var lines = new List<string>();
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(lines.Add));

        BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "environment-opt-in");
        await BrokerDiagnostics.FlushAsync(CancellationToken.None);

        Assert.AreEqual(Path.Combine(Path.GetTempPath(), "broker-diagnostics.client.log"), BrokerDiagnostics.LogPath);
        Assert.HasCount(1, lines);
        Assert.Contains("[client:", lines[0]);
        Assert.Contains("environment-opt-in", lines[0]);
    }

    [TestMethod]
    public void Log_WhenDisabled_WritesNothing()
    {
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", null);
        BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "should-not-appear");

        var path = Path.Combine(_temporaryRoot, "broker-diagnostics.client.log");
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public async Task Enable_ForcesLoggingRegardlessOfEnvVar_AndTagsRoleInLogLine()
    {
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", null);
        BrokerDiagnostics.Enable("broker", _temporaryRoot);
        BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "forced-on");
        await BrokerDiagnostics.FlushAsync(CancellationToken.None);

        var path = Path.Combine(_temporaryRoot, "broker-diagnostics.broker.log");
        Assert.IsTrue(File.Exists(path));
        Assert.Contains("[broker:", await File.ReadAllTextAsync(path, TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Log_WhenAppendFails_SwallowsExceptionAndDoesNotThrow()
    {
        Environment.SetEnvironmentVariable("MFTLIB_BROKER_DIAG", "1");
        // File.AppendAllText does not create missing directories, so pointing
        // diagnostics at one that was never created makes the write throw.
        var missingDirectory = Path.Combine(_temporaryRoot, "missing-subdir");
        BrokerDiagnostics.Enable("client", missingDirectory);

        BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "should-not-throw");
        await BrokerDiagnostics.FlushAsync(CancellationToken.None);
        Assert.IsFalse(Directory.Exists(missingDirectory));
    }

    [TestMethod]
    public async Task LogFrame_WhenEnabled_AppendsFrameTraceLine()
    {
        BrokerDiagnostics.Enable("client", _temporaryRoot);
        BrokerDiagnostics.LogFrame("test-C-3", "read", 6, 42);
        await BrokerDiagnostics.FlushAsync(CancellationToken.None);

        var path = Path.Combine(_temporaryRoot, "broker-diagnostics.client.log");
        Assert.IsTrue(File.Exists(path));
        var line = await File.ReadAllTextAsync(path, TestContext.CancellationToken);
        Assert.Contains("frame read kind=6 len=42 t=", line);
        Assert.Contains(":test-C-3]", line);
    }

    [TestMethod]
    [DataRow("ui")]
    [DataRow("Client-2_test")]
    [DataRow("-")]
    [DataRow("_")]
    public void Enable_ValidRole_UsesRoleSpecificFile(string role)
    {
        BrokerDiagnostics.Enable(role, _temporaryRoot);
        Assert.AreEqual(Path.Combine(_temporaryRoot, $"broker-diagnostics.{role}.log"), BrokerDiagnostics.LogPath);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("../ui")]
    [DataRow("ui\\broker")]
    [DataRow("ui.log")]
    [DataRow("ui role")]
    [DataRow("ui:")]
    [DataRow("ui\0")]
    [DataRow("\u00e9")]
    public void Enable_InvalidRole_RejectsWithoutChangingDiagnostics(string? role)
    {
        var originalPath = BrokerDiagnostics.LogPath;
        Assert.ThrowsExactly<ArgumentException>(() => BrokerDiagnostics.Enable(role!, _temporaryRoot));
        Assert.IsFalse(BrokerDiagnostics.Enabled);
        Assert.AreEqual(originalPath, BrokerDiagnostics.LogPath);
    }

    [TestMethod]
    [DataRow(null, typeof(ArgumentNullException))]
    [DataRow("", typeof(ArgumentException))]
    [DataRow(" ", typeof(ArgumentException))]
    public void Enable_InvalidLogDirectory_RejectsWithoutChangingDiagnostics_Issue1556(
        string? logDirectory, Type expectedException)
    {
        var originalPath = BrokerDiagnostics.LogPath;

        var exception = Assert.Throws<ArgumentException>(() => BrokerDiagnostics.Enable("client", logDirectory!));
        Assert.AreEqual(expectedException, exception.GetType());
        Assert.IsFalse(BrokerDiagnostics.Enabled);
        Assert.AreEqual(originalPath, BrokerDiagnostics.LogPath);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task Log_DifferentRoles_HeldFileDoesNotDropOtherRoleRecords()
    {
        BrokerDiagnostics.Enable("ui", _temporaryRoot);
        var clientPath = BrokerDiagnostics.LogPath;
        BrokerDiagnostics.Enable("broker", _temporaryRoot);
        var brokerPath = BrokerDiagnostics.LogPath;
        Exception? appendFailure = null;
        var clientWriter = new BrokerDiagnosticsWriter(line =>
        {
            try
            {
                File.AppendAllText(clientPath, line + Environment.NewLine);
            }
            catch (Exception exception)
            {
                appendFailure = exception;
                throw;
            }
        }, () => "ui");
        var brokerWriter = new BrokerDiagnosticsWriter(
            line => File.AppendAllText(brokerPath, line + Environment.NewLine), () => "broker");
        try
        {
            await using (new FileStream(clientPath, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                Assert.IsTrue(clientWriter.TryEnqueue("held-client-record"));
                for (var index = 0; index < 20; index++)
                {
                    Assert.IsTrue(brokerWriter.TryEnqueue($"broker-record-{index}"));
                }

                await Task.WhenAll(clientWriter.FlushAsync(CancellationToken.None),
                    brokerWriter.FlushAsync(CancellationToken.None)).WaitAsync(TestContext.CancellationToken);
            }

            Assert.IsNotNull(appendFailure);
            var failure = appendFailure;
            Assert.IsTrue(clientWriter.TryEnqueue("client-recovered"));
            await clientWriter.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
            var clientLines = await File.ReadAllLinesAsync(clientPath, TestContext.CancellationToken);
            Assert.Contains($"1 records dropped: append failed: {failure.GetType().Name}: {failure.Message}", clientLines[0]);
            Assert.IsFalse(clientLines[0].Contains("buffer full", StringComparison.Ordinal));
            Assert.AreSequenceEqual(["client-recovered"], [.. clientLines.Skip(1)]);
            Assert.AreSequenceEqual([.. Enumerable.Range(0, 20).Select(index => $"broker-record-{index}")], await File.ReadAllLinesAsync(brokerPath, TestContext.CancellationToken));
        }
        finally
        {
            clientWriter.Complete();
            brokerWriter.Complete();
            await Task.WhenAll(clientWriter.FlushAsync(CancellationToken.None),
                brokerWriter.FlushAsync(CancellationToken.None)).WaitAsync(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task Log_CarriesChannelTag()
    {
        BrokerDiagnostics.Enable("broker", _temporaryRoot);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(lines.Enqueue, () => "broker"));
        var host = new JournalBrokerHost(new ScriptedVolumeAccess { CursorQuery = _ => default }, new FakeTimeProvider());
        await using var broker = new InProcessBroker(host);
        var seenTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var drive in new[] { 'C', 'D', 'C' })
        {
            await using var channel = await broker.Process.OpenChannelAsync(drive,
                new StartWatchFrame(default), CancellationToken.None).WaitAsync(TestContext.CancellationToken);
            Assert.AreEqual(BrokerFrameKind.Error,
                (await channel.ReadAsync(CancellationToken.None).AsTask().WaitAsync(TestContext.CancellationToken))?.Kind);
            await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
            var traces = lines.Where(line => line.Contains($" kind={(byte)BrokerFrameKind.StartWatch} ", StringComparison.Ordinal))
                .Select(line => BrokerFrameTraceRegex().Match(line))
                .ToArray();
            Assert.AreSequenceEqual(["read", "write"], [.. traces.Select(trace => trace.Groups["direction"].Value)], SequenceOrder.InAnyOrder);
            var tag = traces[0].Groups["tag"].Value;
            Assert.AreEqual(tag, traces[1].Groups["tag"].Value, $"Client and host tags differ for volume {drive}.");
            Assert.IsTrue(seenTags.Add(tag), "Each channel must have its own identity, including repeated drives.");
            lines.Clear();
        }
    }

    [TestMethod]
    public async Task Log_ConcurrentWritersFromEightChannels_LoseNoLine()
    {
        BrokerDiagnostics.Enable("client", _temporaryRoot);
        var lines = new List<string>();
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(lines.Add));
        var start = new TestGate();

        var writers = Enumerable.Range(0, 8).Select(channelIndex => Task.Run(async () =>
        {
            await start.WaitForReleaseAsync(CancellationToken.None);
            var channel = $"test-{(char)('C' + channelIndex)}-{channelIndex}";
            for (var lineIndex = 0; lineIndex < 200; lineIndex++)
            {
                BrokerDiagnostics.Log(channel, "line " + lineIndex);
            }
        }, TestContext.CancellationToken)).ToArray();
        start.Release();
        await Task.WhenAll(writers).WaitAsync(TestContext.CancellationToken);
        await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.HasCount(1600, lines);
        for (var channelIndex = 0; channelIndex < 8; channelIndex++)
        {
            var tag = $":test-{(char)('C' + channelIndex)}-{channelIndex}]";
            Assert.AreEqual(200, lines.Count(line => line.Contains(tag, StringComparison.Ordinal)), tag);
        }
    }

    [TestMethod]
    public async Task Log_BlockedSink_DoesNotBlockCaller()
    {
        BrokerDiagnostics.Enable("client", _temporaryRoot);
        var gate = new TestGate();
        var lines = new List<string>();
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(line =>
        {
            gate.MarkEntered();
            gate.WaitForRelease(TestContext.CancellationToken);
            lines.Add(line);
        }));

        var callerTask = Task.CompletedTask;
        try
        {
            BrokerDiagnostics.Log("test-C-1", "parks the sink");
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            const string otherChannel = "test-D-1";
            callerTask = Task.Run(() =>
            {
                for (var index = 0; index < 100; index++)
                {
                    BrokerDiagnostics.Log(otherChannel, "queued " + index);
                }
            }, TestContext.CancellationToken);
            await callerTask.WaitAsync(TestContext.CancellationToken);

            gate.Release();
            await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
            Assert.HasCount(101, lines);
        }
        finally
        {
            gate.Release();
            await callerTask.WaitAsync(TestContext.CancellationToken);
            await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task Log_QueueFull_DropsAndReportsCount()
    {
        BrokerDiagnostics.Enable("client", _temporaryRoot);
        var gate = new TestGate();
        var lines = new List<string>();
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(line =>
        {
            gate.MarkEntered();
            gate.WaitForRelease(TestContext.CancellationToken);
            lines.Add(line);
        }));

        try
        {
            BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "parks the sink");
            await gate.Entered.WaitAsync(TestContext.CancellationToken);
            for (var index = 0; index < BrokerDiagnosticsWriter.Capacity + 5; index++)
            {
                BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "fill " + index);
            }

            gate.Release();
            await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

            Assert.ContainsSingle(line => line.Contains("5 records dropped: queue full", StringComparison.Ordinal), lines);
            Assert.HasCount(1 + BrokerDiagnosticsWriter.Capacity + 1, lines);
        }
        finally
        {
            gate.Release();
            await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);
        }
    }

    [TestMethod]
    public async Task Log_SinkThrowsThenRecovers_CountsFailureAndReportsOnNextAppend()
    {
        BrokerDiagnostics.Enable("client", _temporaryRoot);
        var lines = new List<string>();
        var attempts = 0;
        BrokerDiagnostics.Dependencies.InstallWriter(new BrokerDiagnosticsWriter(line =>
        {
            if (Interlocked.Increment(ref attempts) <= 2)
            {
                throw new IOException("sink offline");
            }

            lines.Add(line);
        }));

        BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "first");
        BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "second");
        BrokerDiagnostics.Log(BrokerDiagnostics.ControlChannel, "third");
        await BrokerDiagnostics.FlushAsync(CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.HasCount(2, lines);
        Assert.Contains("2 records dropped: append failed: IOException: sink offline", lines[0]);
        Assert.Contains("third", lines[1]);
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT[\d:.]+Z  \[broker:\d+:(?<tag>[^\]]+)\]  frame (?<direction>read|write) kind=\d+ len=17 t=\d+$")]
    private static partial Regex BrokerFrameTraceRegex();

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task FlushAsync_WithNoWriterInstalled_CompletesAtOnce()
    {
        BrokerDiagnostics.Dependencies.ResetToDefaults();

        var flush = BrokerDiagnostics.FlushAsync(CancellationToken.None);

        Assert.IsTrue(flush.IsCompletedSuccessfully);
        await flush;
    }
}
