using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Direct;

namespace MFTLib.Tests;

// The Direct sample's local-volume flow over a scripted source: elevation, streamed search, and producer failures.
public sealed partial class DirectHostTests
{
    [TestMethod]
    public void Run_LocalSourceNotElevatedAndUnattended_SkipsTheScanAndReturnsOne()
    {
        using var unattended = new UnattendedEnvironmentScope("1");
        var lines = new List<string>();
        var host = HostOver(lines);
        host._isElevated = () => false;

        var result = host.RunWithElevation(["scan", "C"], ElevationNeed.SelfElevate, () =>
            throw new AssertFailedException("An unelevated unattended run must not scan."));

        Assert.AreEqual(1, result);
        Assert.Contains(line => line.Contains("AUTOMATIC ELEVATION FAILED"), lines);
    }

    [TestMethod]
    public void Run_LocalSourceElevated_ScansWhatTheSourceProducesAndRedirectsOutput()
    {
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options)) { _isElevated = () => true };
        DirectArguments? seen = null;

        var result = host.RunWithElevation(["search", "C", "--name", "a.txt", "--include-freed"], ElevationNeed.SelfElevate, () =>
        {
            Assert.IsTrue(DirectArguments.TryParse(["search", "C", "--name", "a.txt", "--include-freed"], out var parsed, out var error), error);
            seen = parsed;
            host.RunSourceAsync(parsed!, ScriptedSource(), new VolumeKey('C'), CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        });

        Assert.AreEqual(0, result);
        Assert.AreEqual(string.Empty, output.ToString(), "Elevated output goes to output.log.");
        var log = File.ReadAllText(host.OutputLogPath);
        Assert.IsTrue(seen!.IncludeFreed);
        Assert.Contains("a.txt  100  deleted=False", log);
        Assert.Contains("a.txt  7  deleted=True", log);

        var followUp = host.Run([]);

        Assert.AreEqual(2, followUp);
        Assert.Contains("Usage:", output.ToString(), "After the elevated run the original borrowed writer is restored.");
    }

    [TestMethod]
    public async Task Run_LocalSourceWithoutIncludeFreed_HidesTheDeletedRow()
    {
        Assert.IsTrue(DirectArguments.TryParse(["search", "C", "--name", "a.txt"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));

        await host.RunSourceAsync(parsed!, ScriptedSource(), new VolumeKey('C'), CancellationToken.None);

        var report = output.ToString();
        Assert.DoesNotContain("deleted=", report, report);
        Assert.Contains("2 entries", report);
    }

    [TestMethod]
    public async Task Run_DocumentedLocalStreamedSearch_StreamsMatchingFilesAndRefusesUnelevatedUnattended()
    {
        string[] command = ["search", "C", "--source", "local", "--name", "*.log", "--files", "--stream", "--limit", "20"];
        Assert.IsTrue(DirectArguments.TryParse(command, out var parsed, out var error), error);
        await using var elevatedOutput = new StringWriter();
        var elevatedHost = new SampleHost(elevatedOutput, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(5, ".", 5) { IsDirectory = true },
            new SyntheticRow(6, "logs", 5) { IsDirectory = true },
            new SyntheticRow(7, "app.log", 6) { Size = 42 },
            new SyntheticRow(8, "pending.log", 6) { Size = null },
            new SyntheticRow(9, "archive.log", 5) { IsDirectory = true },
            new SyntheticRow(10, "Notes.txt", 5) { Size = 11 }
        ]));

        await elevatedHost.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None);

        var elevatedLines = elevatedOutput.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        var matches = elevatedLines.Where(line => line.Contains(".log", StringComparison.Ordinal) && !line.StartsWith("Indexing ", StringComparison.Ordinal)).ToList();
        Assert.AreSequenceEqual(
            [
                $"{Path.Combine(TemporaryDirectoryPath, "logs", "app.log")}  42",
                $"{Path.Combine(TemporaryDirectoryPath, "logs", "pending.log")}  ?"
            ], matches, SequenceOrder.InAnyOrder, elevatedOutput.ToString());
        Assert.IsTrue(elevatedLines.Contains("2 entries"), elevatedOutput.ToString());

        using var unattended = new UnattendedEnvironmentScope("1");
        await using var unattendedOutput = new StringWriter();
        var unattendedHost = new SampleHost(unattendedOutput, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider()) { _isElevated = () => false };

        var unattendedResult = unattendedHost.RunWithElevation(command, ElevationNeed.SelfElevate, () =>
            throw new AssertFailedException("An unelevated unattended run must not scan."));

        Assert.AreEqual(1, unattendedResult);
        Assert.Contains("Running unattended (MFTLIB_SAMPLE_UNATTENDED=1): elevation skipped, no prompt shown.", unattendedOutput.ToString());
        Assert.Contains("AUTOMATIC ELEVATION FAILED.", unattendedOutput.ToString());
    }

    [TestMethod]
    public async Task Run_DuplicateNamesOverAScriptedSource_ListsTheGroup()
    {
        Assert.IsTrue(DirectArguments.TryParse(["duplicate-names", "C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));

        await host.RunSourceAsync(parsed!, ScriptedSource(), new VolumeKey('C'), CancellationToken.None);

        Assert.Contains("a.txt: 2 entries", output.ToString());
    }

    [TestMethod]
    public async Task Run_RootThatIsOffline_ReportsItAndReturnsOne()
    {
        Assert.IsTrue(DirectArguments.TryParse(["scan", "Q"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('Q'), Path.Combine(TemporaryDirectoryPath, "missing-root"), 4242).Apply(options));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.RunSourceAsync(parsed!, ScriptedSource(), new VolumeKey('Q'), CancellationToken.None));
        Assert.Contains("The root is offline; nothing was scanned.", exception.Message);
    }

    [TestMethod]
    public async Task Run_ScanThatFails_ReportsTheProducerFailure()
    {
        Assert.IsTrue(DirectArguments.TryParse(["scan", "C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => throw new IOException("volume unreadable")));

        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None));
        Assert.Contains("The root failed (", exception.Message);
        Assert.Contains("volume unreadable", exception.Message);
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void Run_LocalSourceOffWindows_SkipsTheElevationFlowAndReportsThePlatform()
    {
        var lines = new List<string>();
        var host = HostOver(lines);

        var result = host.Run(["scan", "C"]);

        Assert.AreEqual(1, result);
        Assert.Contains(line => line.StartsWith("Error: ", StringComparison.Ordinal) && line.Contains("the MFT is read on Windows only") && line.Contains("PlatformWithoutMft"), lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Run_WrappedFailure_NamesTheTypeAndEveryInnerExceptionWithoutAStackTrace()
    {
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider())
        {
            _isElevated = () => true
        };

        var result = host.RunWithElevation(["scan", "C"], ElevationNeed.SelfElevate, () =>
            throw new AggregateException("outer failure", new IOException("inner detail", new InvalidOperationException("root cause"))));

        Assert.AreEqual(1, result);
        var report = File.ReadAllText(host.OutputLogPath);
        Assert.IsTrue(report.Contains("Error: AggregateException: outer failure", StringComparison.Ordinal), report);
        Assert.IsTrue(report.Contains("caused by IOException: inner detail", StringComparison.Ordinal), report);
        Assert.IsTrue(report.Contains("caused by InvalidOperationException: root cause", StringComparison.Ordinal), report);
        Assert.IsFalse(report.Contains("   at ", StringComparison.Ordinal), report);
    }

    static MftIndexSource ScriptedSource()
    {
        return SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(5, ".", 5) { IsDirectory = true },
            new SyntheticRow(6, "docs", 5) { IsDirectory = true },
            new SyntheticRow(7, "a.txt", 6) { Size = 100 },
            new SyntheticRow(8, "a.txt", 5) { Size = 3 },
            new SyntheticRow(9, "a.txt", 5) { Size = 7, IsTombstone = true }
        ]));
    }
}
