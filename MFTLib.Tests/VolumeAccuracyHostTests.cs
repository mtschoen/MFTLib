using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VolumeAccuracy;

namespace MFTLib.Tests;

// The accuracy check end to end with no real volume: a scripted MFT source whose root is a temporary directory, the real
// directory walk of that directory and the real restat. The clock is fixed after every file's timestamps, so nothing
// counts as volatile unless a test moves a timestamp past it. Runs on every platform.
[TestClass]
[DoNotParallelize]
public sealed class VolumeAccuracyHostTests : IDisposable
{
    static readonly DateTimeOffset ScanStart = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    readonly TempDirectory _volume = new("mftlib-accuracy");
    readonly TempDirectory _reports = new("mftlib-accuracy-report");

    public TestContext TestContext { get; set; } = null!;

    public void Dispose()
    {
        _volume.Dispose();
        _reports.Dispose();
    }

    string At(params string[] segments) => Path.Combine([_volume.Path, .. segments]);

    void WriteVolume()
    {
        Directory.CreateDirectory(At("docs"));
        File.WriteAllBytes(At("docs", "a.txt"), new byte[100]);
        File.WriteAllBytes(At("b.txt"), new byte[3]);
    }

    // The rows MFTLib would read from the tree WriteVolume made, last-write times included.
    SyntheticRow[] AgreeingRows() =>
    [
        new(5, ".", 5) { IsDirectory = true },
        new(20, "docs", 5) { IsDirectory = true, LastWriteTime = Directory.GetLastWriteTimeUtc(At("docs")) },
        new(21, "a.txt", 20) { Size = 100, LastWriteTime = File.GetLastWriteTimeUtc(At("docs", "a.txt")) },
        new(22, "b.txt", 5) { Size = 3, LastWriteTime = File.GetLastWriteTimeUtc(At("b.txt")) }
    ];

    async Task<(int ExitCode, string Output)> RunAsync(SyntheticRow[] rows, params string[] flags)
    {
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["C", .. flags], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _volume.Path, new FakeTimeProvider(ScanStart), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), _volume.Path, 4242).Apply(options));
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => rows));
        var exitCode = await host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None);
        return (exitCode, output.ToString());
    }

    [TestMethod]
    public async Task Accuracy_ATreeMatchingItsRows_PassesWithExitCodeZero()
    {
        WriteVolume();

        var (exitCode, output) = await RunAsync(AgreeingRows());

        Assert.AreEqual(0, exitCode, output);
        Assert.Contains("Read 4 MFTLib rows; walking ", output);
        Assert.Contains($"{"matched",-30} {3,12}  agreement", output);
        Assert.Contains($"{"ntfs-metafile",-30} {1,12}  explained", output);
        Assert.Contains("Result: PASS, no unexplained differences.", output);
    }

    [TestMethod]
    public async Task Accuracy_MissingMisplacedAndMisSizedRows_FailWithExampleOfEachAndExitCodeThree()
    {
        WriteVolume();
        await File.WriteAllBytesAsync(At("unlisted.txt"), new byte[8], TestContext.CancellationToken);
        SyntheticRow[] rows =
        [
            new(5, ".", 5) { IsDirectory = true },
            new(20, "docs", 5) { IsDirectory = true },
            new(21, "a.txt", 20) { Size = 99 },
            new(22, "b.txt", 5) { Size = 3 },
            new(23, "phantom.txt", 5) { Size = 1 }
        ];

        var (exitCode, output) = await RunAsync(rows, "--examples", "1");

        Assert.AreEqual(SampleHost.UnexplainedDifferencesExitCode, exitCode, output);
        Assert.Contains($"    {At("unlisted.txt")} (8 bytes)", output);
        Assert.Contains($"    {At("phantom.txt")}: record 23, file, absent now", output);
        Assert.Contains($"    {At("docs", "a.txt")}: size walk 100, MFTLib 99, now 100;", output);
        Assert.Contains("Result: FAIL, 3 unexplained differences.", output);
    }

    [TestMethod]
    [DataRow(false, false, 0, DisplayName = "unchanged file with unknown size")]
    [DataRow(true, false, 0, DisplayName = "changing file with unknown size (issue 1835)")]
    [DataRow(true, true, 1, DisplayName = "changing file with unknown size and a last-write difference (issue 1835)")]
    public async Task Accuracy_ARowWithNoKnownSize_FailsAsSizeUnknownInsteadOfPassing(
        bool changed, bool lastWriteDiffers, int expectedVolatile)
    {
        WriteVolume();
        if (changed)
        {
            File.SetLastWriteTimeUtc(At("docs", "a.txt"), ScanStart.UtcDateTime.AddMinutes(1));
        }

        var rows = AgreeingRows();
        var lastWrite = lastWriteDiffers ? ScanStart.UtcDateTime.AddDays(-1) : rows[2].LastWriteTime;
        rows[2] = new SyntheticRow(21, "a.txt", 20) { Size = null, LastWriteTime = lastWrite };

        var (exitCode, output) = await RunAsync(rows, "--compare-last-write");

        Assert.AreEqual(SampleHost.UnexplainedDifferencesExitCode, exitCode, output);
        Assert.Contains($"{"mftlib-size-unknown",-30} {1,12}  UNEXPLAINED", output);
        Assert.Contains($"{"volatile",-30} {expectedVolatile,12}  explained", output);
        Assert.Contains($"{"last-write-mismatch",-30} {0,12}  UNEXPLAINED", output);
        Assert.Contains($"{"matched",-30} {2,12}  agreement", output);
        Assert.Contains("Result: FAIL, 1 unexplained differences.", output);
    }

    [TestMethod]
    public async Task Accuracy_ARootThatSettlesOffline_StopsBeforeComparingAnything()
    {
        WriteVolume();
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _volume.Path, new FakeTimeProvider(ScanStart),
            prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), _volume.Path, 4242).Apply(options) with { StatedRootPresence = false });
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => AgreeingRows()));

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None));

        Assert.Contains("offline", failure.Message);
        Assert.DoesNotContain("Result:", output.ToString());
        Assert.DoesNotContain("walking", output.ToString());
    }

    [TestMethod]
    public async Task Accuracy_ARootThatSettlesFailed_NamesTheFailureKindAndMessage()
    {
        WriteVolume();
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _volume.Path, new FakeTimeProvider(ScanStart),
            prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), _volume.Path, 4242).Apply(options));
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => throw new IOException("volume unreadable")));

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None));

        Assert.Contains("The root failed (", failure.Message);
        Assert.Contains("volume unreadable", failure.Message);
        Assert.DoesNotContain("Result:", output.ToString());
    }

    [TestMethod]
    public void EntryPoint_UnknownOption_PrintsUsageAndReturnsTwo()
    {
        var entryPoint = typeof(SampleHost).Assembly.EntryPoint!;
        var originalOut = Console.Out;
        using var captured = new StringWriter();
        object? exitCode;
        try
        {
            Console.SetOut(captured);
            exitCode = entryPoint.Invoke(null, [new[] { "--no-such-option" }]);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.AreEqual(2, exitCode);
        Assert.Contains("Usage:", captured.ToString());
    }

    [TestMethod]
    public async Task Accuracy_AFileChangedAfterTheScanStarted_IsVolatileNotADefect()
    {
        WriteVolume();
        File.SetLastWriteTimeUtc(At("b.txt"), ScanStart.UtcDateTime.AddMinutes(1));
        var rows = AgreeingRows();
        rows[3] = new SyntheticRow(22, "b.txt", 5) { Size = 2 };

        var (exitCode, output) = await RunAsync(rows);

        Assert.AreEqual(0, exitCode, output);
        Assert.Contains($"{"volatile",-30} {1,12}  explained", output);
    }

    [TestMethod]
    public async Task Accuracy_ARowDeletedBelowADirectoryChangedAfterTheScanStarted_IsExplainedAsDeleted()
    {
        WriteVolume();
        Directory.SetLastWriteTimeUtc(At("docs"), ScanStart.UtcDateTime.AddMinutes(1));
        SyntheticRow[] rows =
        [
            .. AgreeingRows(),
            new(23, "work", 20) { IsDirectory = true },
            new(24, "deleted.txt", 23) { Size = 1 }
        ];

        var (exitCode, output) = await RunAsync(rows);

        Assert.AreEqual(0, exitCode, output);
        Assert.Contains($"{"deleted-after-scan",-30} {2,12}  explained", output);
        Assert.Contains($"    {At("docs", "work", "deleted.txt")}: record 24, file, absent now; {At("docs")} changed at ", output);
    }

    [TestMethod]
    public async Task Accuracy_AScanOnlyRowWhoseFileIsPresent_StaysUnexplained()
    {
        WriteVolume();
        var rows = AgreeingRows();
        var walkMissed = new SyntheticRow(23, "c.txt", 20) { Size = 1 };

        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _volume.Path, new FakeTimeProvider(ScanStart), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), _volume.Path, 4242).Apply(options))
        {
            _probeEntry = path => path == At("docs", "c.txt") ? new EntryProbeResult(false, 1, default, default) : EntryProbe.Probe(path)
        };
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => [.. rows, walkMissed]));

        var exitCode = await host.RunSourceAsync(parsed!, source, new VolumeKey('C'), TestContext.CancellationToken);

        Assert.AreEqual(SampleHost.UnexplainedDifferencesExitCode, exitCode, output.ToString());
        Assert.Contains($"    {At("docs", "c.txt")}: record 23, file, present now", output.ToString());
    }

    [TestMethod]
    public async Task Accuracy_ASizeThatNeitherPassSawAtTheRestat_IsSizeChanging()
    {
        WriteVolume();
        var rows = AgreeingRows();
        rows[3] = new SyntheticRow(22, "b.txt", 5) { Size = 2 };
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _volume.Path, new FakeTimeProvider(ScanStart), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), _volume.Path, 4242).Apply(options))
        {
            // The file grows between the walk and the restat.
            _probeEntry = path =>
            {
                File.WriteAllBytes(path, new byte[8]);
                return EntryProbe.Probe(path);
            }
        };
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => rows));

        var exitCode = await host.RunSourceAsync(parsed!, source, new VolumeKey('C'), TestContext.CancellationToken);

        Assert.AreEqual(0, exitCode, output.ToString());
        Assert.Contains($"{"size-changing",-30} {1,12}  explained", output.ToString());
    }

    [TestMethod]
    public async Task Accuracy_AStableSizeMismatch_StaysUnexplained()
    {
        WriteVolume();
        var rows = AgreeingRows();
        rows[3] = new SyntheticRow(22, "b.txt", 5) { Size = 2 };

        var (exitCode, output) = await RunAsync(rows);

        Assert.AreEqual(SampleHost.UnexplainedDifferencesExitCode, exitCode, output);
        Assert.Contains($"{"size-mismatch",-30} {1,12}  UNEXPLAINED", output);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)] // only Win32 path handling strips a trailing space or dot
    [TestCategory("OsSpecific")]
    public async Task Accuracy_NamesEndingInASpaceOrADot_AreWalkedAndRestatedAsTheyAreOnDisk()
    {
        const string extended = @"\\?\";
        string[] names = ["leaf", "leaf ", "dot", "dot."];
        try
        {
            List<SyntheticRow> rows = [new(5, ".", 5) { IsDirectory = true }];
            uint record = 20;
            foreach (var name in names)
            {
                Directory.CreateDirectory(extended + At(name));
                rows.Add(new SyntheticRow(record, name, 5) { IsDirectory = true });
                // A different length per directory, so reading a sibling instead shows as a size mismatch.
                var size = name.Length + (int)(record - 20) * 10;
                await File.WriteAllBytesAsync(extended + At(name, "inner. "), new byte[size], TestContext.CancellationToken);
                rows.Add(new SyntheticRow(record + 1, "inner. ", record) { Size = size });
                record += 2;
            }

            var (exitCode, output) = await RunAsync([.. rows]);

            Assert.AreEqual(0, exitCode, output);
            Assert.Contains($"{"matched",-30} {8,12}  agreement", output);
            Assert.AreEqual((false, 64L), (EntryProbe.Probe(At("dot.", "inner. "))!.IsDirectory, EntryProbe.Probe(At("dot.", "inner. "))!.Size));
            Assert.AreEqual(64L, EntryProbe.ProbeManaged(At("dot.", "inner. "))!.Size);
        }
        finally
        {
            foreach (var name in names.Where(name => Directory.Exists(extended + At(name))))
            {
                Directory.Delete(extended + At(name), recursive: true);
            }
        }
    }

    [TestMethod]
    public void Probe_APathThatCannotBeQueried_IsUnreadableRatherThanAbsent()
    {
        var tooLong = At(new string('n', 300));

        Assert.AreSame(EntryProbeResult.Unreadable, EntryProbe.Probe(tooLong));
        Assert.AreSame(EntryProbeResult.Unreadable, EntryProbe.ProbeManaged(tooLong));
        Assert.IsNull(EntryProbe.Probe(At("no-directory", "absent.txt")));
    }

    [TestMethod]
    public async Task Accuracy_WithAReportPath_WritesTheSameReportToThatFile()
    {
        WriteVolume();
        var reportPath = Path.Combine(_reports.Path, "accuracy.txt");

        var (exitCode, output) = await RunAsync(AgreeingRows(), "--report", reportPath, "--compare-last-write");

        Assert.AreEqual(0, exitCode, output);
        var report = await File.ReadAllTextAsync(reportPath, TestContext.CancellationToken);
        Assert.Contains("last-write compared: yes", report);
        Assert.Contains(report, output);
        Assert.Contains($"Report written to {reportPath}", output);
    }

    [TestMethod]
    public void Accuracy_RootDirectoryThatCannotBeListed_FailsWithTheListingErrorInsteadOfPassing()
    {
        WriteVolume();
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["C"], out var parsed, out var error), error);
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _reports.Path, new FakeTimeProvider(ScanStart), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), _volume.Path, 4242).Apply(options)) { _isElevated = () => true };
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
        {
            Directory.Delete(_volume.Path, recursive: true);
            return
            [
                new SyntheticRow(5, ".", 5) { IsDirectory = true },
                new SyntheticRow(22, "b.txt", 5) { Size = 3 }
            ];
        }));

        var exitCode = host.RunWithElevation(["C"], ElevationNeed.SelfElevate, () =>
            host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None)
                .GetAwaiter().GetResult());

        var log = File.ReadAllText(host.OutputLogPath);
        Assert.AreEqual(1, exitCode, log);
        Assert.Contains("Error: DirectoryNotFoundException:", log);
        Assert.DoesNotContain("Result: PASS", log);
    }

    [TestMethod]
    public void Walk_ListsHiddenEntriesCountsInaccessibleChildDirectoriesAndThrowsOnUnreadableRoot()
    {
        WriteVolume();
        File.SetAttributes(At("b.txt"), FileAttributes.Hidden);
        var locked = Directory.CreateDirectory(At("locked")).FullName;
        var vanished = Directory.CreateDirectory(At("vanished")).FullName;
        var missing = At("missing");

        var walk = DirectoryWalk.Run(_volume.Path, directory => directory == locked
            ? throw new UnauthorizedAccessException("denied")
            : DirectoryWalk.List(directory == vanished ? missing : directory), CancellationToken.None);

        Assert.AreSequenceEqual([At("b.txt"), At("docs"), At("docs", "a.txt"), locked, vanished],
            walk.Entries.Select(entry => entry.Path).Order(StringComparer.Ordinal).ToArray());
        Assert.AreEqual(100, walk.Entries.Single(entry => entry.Path == At("docs", "a.txt")).Size);
        Assert.AreSequenceEqual([locked, vanished],
            walk.Inaccessible.Select(entry => entry.Path).Order(StringComparer.Ordinal).ToArray());
        Assert.AreEqual("UnauthorizedAccessException: denied", walk.Inaccessible.Single(entry => entry.Path == locked).Reason);
        Assert.StartsWith("DirectoryNotFoundException: ", walk.Inaccessible.Single(entry => entry.Path == vanished).Reason);
        Assert.ThrowsExactly<DirectoryNotFoundException>(() => DirectoryWalk.Run(missing, CancellationToken.None));
    }

    [TestMethod]
    public void Walk_ACancelledToken_StopsBeforeListing()
    {
        Assert.ThrowsExactly<OperationCanceledException>(() => DirectoryWalk.Run(_volume.Path, new CancellationToken(canceled: true)));
    }

    [TestMethod]
    public void Probe_ReportsAFileADirectoryAndAnAbsentPath()
    {
        WriteVolume();

        var file = EntryProbe.Probe(At("docs", "a.txt"));
        var directory = EntryProbe.Probe(At("docs"));

        Assert.IsNotNull(file);
        Assert.AreEqual((false, 100L), (file.IsDirectory, file.Size));
        Assert.IsTrue(file.LatestChangeUtc >= file.LastWriteTimeUtc);
        Assert.AreEqual(true, directory?.IsDirectory);
        Assert.IsNull(EntryProbe.Probe(At("absent.txt")));
        Assert.IsNull(EntryProbe.ProbeManaged(At("absent.txt")));
        Assert.AreEqual((true, 0L), (EntryProbe.ProbeManaged(At("docs"))!.IsDirectory, EntryProbe.ProbeManaged(At("docs"))!.Size));
    }

    [TestMethod]
    public void ProbeManaged_TakesTheLaterOfCreationAndLastWriteAsTheLatestChange()
    {
        WriteVolume();
        var copied = At("copied.bin");
        File.WriteAllBytes(copied, new byte[4]);
        File.SetLastWriteTimeUtc(copied, File.GetCreationTimeUtc(copied).AddDays(-30));
        var edited = At("edited.bin");
        File.WriteAllBytes(edited, new byte[4]);
        File.SetLastWriteTimeUtc(edited, File.GetCreationTimeUtc(edited).AddDays(30));

        var copiedProbe = EntryProbe.ProbeManaged(copied)!;
        var editedProbe = EntryProbe.ProbeManaged(edited)!;

        Assert.AreEqual(File.GetCreationTimeUtc(copied), copiedProbe.LatestChangeUtc, "a copied file keeps an old write time but was created now");
        Assert.AreEqual(File.GetLastWriteTimeUtc(copied), copiedProbe.LastWriteTimeUtc);
        Assert.AreEqual(File.GetLastWriteTimeUtc(edited), editedProbe.LatestChangeUtc);
        Assert.AreEqual((false, 4L), (editedProbe.IsDirectory, editedProbe.Size));
    }

    [TestMethod]
    public void ArgumentReader_Supplied_ListsOptionsInReadOrder()
    {
        var reader = new ArgumentReader(["--report", "accuracy.txt", "--compare-last-write"]);

        Assert.AreEqual("accuracy.txt", reader.Text("--report"));
        Assert.IsTrue(reader.Flag("--compare-last-write"));

        Assert.AreSequenceEqual(["--report", "--compare-last-write"], reader.Supplied);
    }

    [TestMethod]
    [DataRow("--examples", "99999999999", "Option --examples must be at most 2147483647.")]
    [DataRow("--examples", "abc", "Option --examples needs a whole number, not 'abc'.")]
    [DataRow("--examples", "-3", "Option --examples needs a whole number, not '-3'.")]
    [DataRow("--examples", "--report", "Option --examples needs a value.")]
    public void Parse_ABadNumber_IsRefusedWithTheFirstProblemFound(string option, string value, string expected)
    {
        Assert.IsFalse(VolumeAccuracyArguments.TryParse(["E", option, value, "--report"], out _, out var error));

        Assert.AreEqual(expected, error, "a later problem (--report with no value) does not replace the first");
    }

    [TestMethod]
    [DataRow("C", true)]
    [DataRow("c:", true)]
    [DataRow(@"c:\", true)]
    [DataRow(" c:/ ", true)]
    [DataRow("1", false)]
    [DataRow("CC", false)]
    [DataRow("C:x", false)]
    [DataRow("C;", false)]
    [DataRow("é", false)]
    [DataRow("", false)]
    public void Parse_AcceptsVolumeRootSpellings(string token, bool isDrive)
    {
        Assert.AreEqual(isDrive, VolumeAccuracyArguments.TryParse([token], out _, out _));
    }

    [TestMethod]
    public void Parse_Options_AreReadAndAnythingElseIsRefused()
    {
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["e", "--examples", "9", "--report", "out.txt", "--compare-last-write"], out var parsed, out var error), error);
        Assert.IsTrue(VolumeAccuracyArguments.TryParse(["E:"], out var defaults, out _));

        Assert.AreEqual(new VolumeAccuracyArguments('E', 9, "out.txt", true, false), parsed);
        Assert.AreEqual(new VolumeAccuracyArguments('E', 5, null, false, false), defaults);
        Assert.IsFalse(VolumeAccuracyArguments.TryParse(["E", "--source", "dump"], out _, out var sourceError));
        Assert.AreEqual("Unknown option --source.", sourceError);
        Assert.IsFalse(VolumeAccuracyArguments.TryParse(["E", "--count", "3"], out _, out var strayError));
        Assert.AreEqual("Unknown option --count.", strayError);
        Assert.IsFalse(VolumeAccuracyArguments.TryParse([], out _, out var missingError));
        Assert.AreEqual("Expected exactly one drive letter.", missingError);
        Assert.IsFalse(VolumeAccuracyArguments.TryParse(["E", "F"], out _, out _));
        Assert.IsFalse(VolumeAccuracyArguments.TryParse(["EF"], out _, out var notDriveError));
        Assert.AreEqual("'EF' is not a drive letter.", notDriveError);
        Assert.IsFalse(VolumeAccuracyArguments.TryParse(["E", "--examples"], out _, out var valueError));
        Assert.AreEqual("Option --examples needs a value.", valueError);
        Assert.Contains("VolumeAccuracy DRIVE [--examples N] [--report PATH] [--compare-last-write] [--include-freed]", VolumeAccuracyArguments.Usage);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Run_IncludeFreed_ControlsTheLocalScan(bool includeFreed)
    {
        bool? scanIncludesFreed = null;
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _reports.Path, new FakeTimeProvider(), prepareOptions: options =>
        {
            scanIncludesFreed = options.MftSource?.IncludeFreed;
            throw new InvalidOperationException("Stop before opening a real volume.");
        })
        {
            _isElevated = () => true
        };

        var exitCode = host.Run(includeFreed ? ["E", "--include-freed"] : ["E"]);

        Assert.AreEqual(includeFreed, scanIncludesFreed, output.ToString());
        Assert.AreEqual(1, exitCode);
    }

    [TestMethod]
    public void Run_ACommandLineError_PrintsTheErrorAndUsageAndReturnsTwo()
    {
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _reports.Path, new FakeTimeProvider());

        var exitCode = host.Run(["E", "--examples", "many"]);

        Assert.AreEqual(2, exitCode);
        Assert.Contains("Option --examples needs a whole number, not 'many'.", output.ToString());
        Assert.Contains("Usage: VolumeAccuracy DRIVE", output.ToString());
    }

    [TestMethod]
    public async Task Accuracy_UnknownLastWrite_IsNotComparedAsAZeroTimestamp()
    {
        WriteVolume();
        var rows = AgreeingRows();
        rows[2] = rows[2] with { IsLastWriteTimeUnknown = true };

        var (exitCode, output) = await RunAsync(rows, "--compare-last-write");

        Assert.AreEqual(0, exitCode, output);
        Assert.Contains("Result: PASS, no unexplained differences.", output);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)] // only Windows asks whether the process is elevated
    [TestCategory("OsSpecific")]
    public void RunAndPause_EscapingFailure_PrintsTheErrorAndReturnsOne()
    {
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _reports.Path, new FakeTimeProvider())
        {
            _isElevated = () => throw new InvalidOperationException("root listing failed")
        };

        var exitCode = host.RunAndPause(["E"], ownsWindow: false);

        Assert.AreEqual(1, exitCode);
        Assert.Contains("Error: InvalidOperationException: root listing failed", output.ToString());
    }

    [TestMethod]
    public void Run_ElevatedChildDoesNotComplete_ReportsTheLogAndReturnsOne()
    {
        using var attended = new UnattendedEnvironmentScope(null);
        using var output = new StringWriter();
        var clock = new FakeTimeProvider();
        var host = new SampleHost(output, TextReader.Null, _reports.Path, clock)
        {
            _isElevated = () => false,
            _canSelfElevate = () => true,
            _messageBeep = _ => true,
            _messageBox = (_, _, _, _) =>
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                return SampleHost.MessageBoxResultOk;
            },
            _tryRunElevated = (_, _) => false
        };

        var exitCode = host.RunWithElevation(["E"], ElevationNeed.SelfElevate, () => 0);

        Assert.AreEqual(1, exitCode);
        Assert.Contains("THE ELEVATED RUN DID NOT COMPLETE SUCCESSFULLY.", output.ToString());
        Assert.Contains(host.OutputLogPath, output.ToString());
    }

    [TestMethod]
    public void Run_WrappedFailure_NamesEveryInnerExceptionWithoutAStackTrace()
    {
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, _reports.Path, new FakeTimeProvider())
        {
            _isElevated = () => true
        };

        var exitCode = host.RunWithElevation(["E"], ElevationNeed.SelfElevate, () =>
            throw new AggregateException("outer failure", new IOException("inner detail", new InvalidOperationException("root cause"))));

        Assert.AreEqual(1, exitCode);
        var report = File.ReadAllText(host.OutputLogPath);
        Assert.Contains("Error: AggregateException: outer failure", report);
        Assert.Contains("caused by IOException: inner detail", report);
        Assert.Contains("caused by InvalidOperationException: root cause", report);
        Assert.DoesNotContain("   at ", report);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void Run_UnelevatedAndUnattended_RefusesWithoutPromptingAndReturnsOne()
    {
        var previous = Environment.GetEnvironmentVariable(SampleHost.UnattendedVariableName);
        Environment.SetEnvironmentVariable(SampleHost.UnattendedVariableName, "1");
        try
        {
            using var output = new StringWriter();
            var host = new SampleHost(output, TextReader.Null, _reports.Path, new FakeTimeProvider()) { _isElevated = () => false };

            var exitCode = host.RunAndPause(["E"], ownsWindow: true);

            Assert.AreEqual(1, exitCode, output.ToString());
            Assert.Contains("Running unattended (MFTLIB_SAMPLE_UNATTENDED=1): elevation skipped, no prompt shown.", output.ToString());
            Assert.Contains("AUTOMATIC ELEVATION FAILED.", output.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(SampleHost.UnattendedVariableName, previous);
        }
    }
}
