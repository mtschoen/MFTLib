using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Direct;

namespace MFTLib.Tests;

// The Direct sample's verbs end to end: over a synthetic dump file (the real parser, no elevation) and over a scripted
// source standing in for the live volume of an elevated run. Runs on every platform.
[TestClass]
[DoNotParallelize]
[TestCategory("DumpFile")]
public sealed partial class DirectHostTests : IDisposable
{
    const string DumpRoot = "dump:/D";

    TempDirectory _tempDirectory = null!;
    string TemporaryDirectoryPath => _tempDirectory.Path;
    string _dumpFile = null!;

    [TestInitialize]
    public void Initialize()
    {
        _tempDirectory = new TempDirectory("mftlib-dump", create: false);
        _dumpFile = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Standard());
    }

    public void Dispose()
    {
        FileEntry.Dependencies.ResetToDefaults();
        NativeTestHooks.NativeResetTestState();
        _tempDirectory.Dispose();
    }

    SampleHost HostOver(List<string> lines)
    {
        return new SampleHost(new LineCollectingWriter(lines), TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider())
        {
            _isElevated = () => throw new AssertFailedException("A dump run must not ask about elevation.")
        };
    }

    string[] Dump(params string[] verb) => [.. verb, "D", "--source", "dump", "--dump-file", _dumpFile];

    [TestMethod]
    public void Run_SearchOverADump_ListsTheMatchingRowWithoutElevation()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run(Dump("search", "--name", "notes"));

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        Assert.Contains($"{DumpRoot}/documents/Notes.txt  11", lines, string.Join(Environment.NewLine, lines));
        Assert.Contains("1 entries", lines);
    }

    [TestMethod]
    public void Run_DocumentedExactStreamedDumpSearch_PrintsPhasesMatchAndEntryCountWithoutElevation()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run(
            ["search", "D", "--source", "dump", "--dump-file", _dumpFile, "--name", "Notes.txt", "--exact", "--stream"]);

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        Assert.AreSequenceEqual(
            [
                "  D: Scanning: 16 records of 16",
                "  D: Indexing",
                "  D: Finished: 11 rows (Succeeded)",
                $"{DumpRoot}/documents/Notes.txt  11",
                "1 entries"
            ], lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Run_StreamedSearchWithALimit_StopsAtTheLimit()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run([.. Dump("search", "--stream", "--limit", "2")]);

        Assert.AreEqual(0, result);
        Assert.Contains("2 entries", lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Run_TreeOverADump_PrintsTheRootThenItsChildrenToTheDepth()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run([.. Dump("tree"), "--depth", "1"]);

        Assert.AreEqual(0, result);
        Assert.AreEqual(DumpRoot, lines.First(line => line.StartsWith("dump:", StringComparison.Ordinal)).TrimEnd('/'));
        Assert.Contains("  documents/", lines, string.Join(Environment.NewLine, lines));
        Assert.DoesNotContain(line => line.Contains("Notes.txt"), lines, "depth 1 stops at the root's children");
    }

    [TestMethod]
    public void Run_ChildrenOfADirectory_ListsOnlyItsDirectChildren()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run([.. Dump("children"), "--path", $"{DumpRoot}/documents"]);

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        Assert.Contains($"{DumpRoot}/documents/Notes.txt  11", lines, string.Join(Environment.NewLine, lines));
        Assert.Contains($"{DumpRoot}/documents/Deep  <dir>", lines, string.Join(Environment.NewLine, lines));
        Assert.DoesNotContain(line => line.Contains("leaf.txt"), lines, "a grandchild is not a direct child");
    }

    [TestMethod]
    public void Run_ChildrenWithoutAPath_ListsTheRootRootsChildren()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run(Dump("children"));

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        Assert.Contains($"{DumpRoot}/documents  <dir>", lines, string.Join(Environment.NewLine, lines));
        Assert.DoesNotContain(line => line.Contains("Notes.txt"), lines, "a grandchild is not a direct child");
    }

    [TestMethod]
    public async Task Run_TreeOverSeveralDirectories_ReadsTheRowsOnceAndKeepsTheSortedOrder()
    {
        var lines = new List<string>();
        var host = HostOver(lines);

        var result = host.Run([.. Dump("tree"), "--depth", "4"]);

        Assert.AreEqual(0, result, string.Join(Environment.NewLine, lines));
        var documents = lines.IndexOf("  documents/");
        Assert.IsGreaterThanOrEqualTo(0, documents, string.Join(Environment.NewLine, lines));
        Assert.Contains("    Notes.txt", lines, string.Join(Environment.NewLine, lines));
        Assert.IsTrue(lines.IndexOf("    Deep/") > documents && lines.IndexOf("    Deep/") < lines.IndexOf("    Notes.txt"), string.Join(Environment.NewLine, lines));

        static IEnumerable<FileEntry> Once(IEnumerable<FileEntry> rows, Action entered)
        {
            entered();
            foreach (var row in rows)
            {
                yield return row;
            }
        }

        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            MftSource = MftIndexSources.FromMftDumpFile(_dumpFile, 'D')
        }, CancellationToken.None);
        var enumerations = 0;
        var lookup = SampleHost.ChildLookup(Once(index.Enumerate(new SearchQuery(null), TestContext.CancellationToken), () => Assert.AreEqual(0, enumerations++)));
        Assert.AreEqual(1, enumerations);
        Assert.IsNotEmpty(lookup);
    }

    [TestMethod]
    public void Run_LargestOverADump_ListsTheBiggestFileFirst()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run([.. Dump("largest"), "--count", "1"]);

        Assert.AreEqual(0, result);
        Assert.Contains($"{DumpRoot}/documents/Deep/leaf.txt  22", lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Run_ScanOverADump_PrintsThePhasesAndTheStatusLine()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run(Dump("scan"));

        Assert.AreEqual(0, result);
        Assert.Contains(line => line.StartsWith("Index holds ", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.Contains("Catch-up held; watch supported: False", lines);
        Assert.Contains("D: 4 live files (4 file names), 3 live directories, 0 retained deleted rows", lines, string.Join(Environment.NewLine, lines));
        Assert.Contains("D: 1 files with unknown size, 0 with unknown last-write time, 0 hidden, newest known last write 2019-04-17 18:40:01Z", lines,
            string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Direct_PrintsTheProducer()
    {
        var lines = new List<string>();

        HostOver(lines).Run(Dump("scan"));

        Assert.Contains("producer Mft", lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public async Task Run_ScanOverAScriptedSource_ReportsLiveAndRetainedDeletedCounts()
    {
        Assert.IsTrue(DirectArguments.TryParse(["scan", "C", "--include-freed"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));

        await host.RunSourceAsync(parsed!, ScriptedSource(), new VolumeKey('C'), CancellationToken.None);

        Assert.Contains("C: 2 live files (2 file names), 2 live directories, 1 retained deleted rows", output.ToString());
    }

    [TestMethod]
    public async Task Run_ScanWithCatchUpLoss_PrintsTheLossCause()
    {
        Assert.IsTrue(DirectArguments.TryParse(["scan", "C"], out var parsed, out var error), error);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(),
            prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));
        var producer = new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(5, ".", 5) { IsDirectory = true }
        ])
        {
            CatchUpLoss = volume => SyntheticNotifications.CreateJournalCheckpointLoss(volume,
                JournalCheckpointLossCause.CheckpointTrimmed, JournalCheckpointLossDetection.ScanCatchUp,
                new UsnJournalSettings { MaximumSize = 32768, AllocationDelta = 4096 })
        };

        await host.RunSourceAsync(parsed!, SyntheticIndexSource.Create(producer), new VolumeKey('C'), CancellationToken.None);

        Assert.Contains("Catch-up lost: CheckpointTrimmed", output.ToString());
    }

    [TestMethod]
    public void Run_OpenOfADumpEntry_ReportsTheErrorAndReturnsOne()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run([.. Dump("open"), "--path", $"{DumpRoot}/documents/Notes.txt"]);

        Assert.AreEqual(1, result);
        var description = $"{DumpRoot}/documents/Notes.txt ({new IndexRecordKey { Root = new VolumeKey('D'), RecordNumber = 7, ProducerKind = ProducerKind.Mft, SequenceNumber = 1 }})";
        Assert.Contains(line => line.StartsWith($"{description}: record 7, sequence 1 on D (Mft), ", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.AreEqual($"Error: InvalidOperationException: {description}: Files in an MFT dump cannot be opened through the index.", lines.Single(line => line.StartsWith("Error: ", StringComparison.Ordinal)));
        Assert.DoesNotContain(line => line.StartsWith("  caused by ", StringComparison.Ordinal), lines);
    }

    [TestMethod]
    [DataRow(false, "2020-01-02 03:04:05Z", DisplayName = "534 known last-write timestamp")]
    [DataRow(true, "<unknown>", DisplayName = "534 unknown last-write timestamp")]
    public async Task Run_OpenOfAScriptedEntry_FormatsLastWriteFreshness(
        bool isLastWriteTimeUnknown, string expectedLastWriteTime)
    {
        var path = Path.Combine(TemporaryDirectoryPath, "a.txt");
        File.WriteAllBytes(path, [1, 2, 3]);
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(5, ".", 5) { IsDirectory = true },
            new SyntheticRow(7, "a.txt", 5)
            {
                Size = 3,
                LastWriteTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                IsLastWriteTimeUnknown = isLastWriteTimeUnknown
            }
        ]));
        FileEntry.Dependencies._openById = (_, _, _, mode) =>
            File.OpenHandle(path, FileMode.Open, mode.Access);

        Assert.IsTrue(DirectArguments.TryParse(["open", "C", "--path", path], out var parsed, out var error), error);
        await host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None);

        var report = output.ToString();
        Assert.Contains($"{path} ({new IndexRecordKey { Root = new VolumeKey('C'), RecordNumber = 7, ProducerKind = ProducerKind.Mft, SequenceNumber = 0 }}): record ", report);
        Assert.Contains($"modified {expectedLastWriteTime}, parent ", report);
        Assert.Contains("3 bytes, first 3: 010203", report);
    }

    [TestMethod]
    public void Run_OpenInAnElevatedRun_LogsTheLengthButNoBytes()
    {
        var path = Path.Combine(TemporaryDirectoryPath, "a.txt");
        File.WriteAllBytes(path, [1, 2, 3]);
        using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options)) { _isElevated = () => true };
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
            [new SyntheticRow(5, ".", 5) { IsDirectory = true }, new SyntheticRow(7, "a.txt", 5) { Size = 3 }]));
        FileEntry.Dependencies._openById = (_, _, _, mode) =>
            File.OpenHandle(path, FileMode.Open, mode.Access);
        Assert.IsTrue(DirectArguments.TryParse(["open", "C", "--path", path], out var parsed, out var error), error);

        var result = host.RunWithElevation(["open", "C", "--path", path], ElevationNeed.SelfElevate, () =>
        {
            host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        });

        Assert.AreEqual(0, result);
        Assert.AreEqual(string.Empty, output.ToString(), "Elevated output goes to output.log.");
        var log = File.ReadAllText(host.OutputLogPath);
        Assert.Contains($"{Environment.NewLine}3 bytes{Environment.NewLine}", log);
        Assert.DoesNotContain("010203", log, "the elevated run's log never holds file content");
    }

    [TestMethod]
    public async Task Run_OpenOfADirectoryEntry_ReportsItsHandle()
    {
        await using var output = new StringWriter();
        var host = new SampleHost(output, TextReader.Null, TemporaryDirectoryPath, new FakeTimeProvider(), prepareOptions: options => SyntheticRoot.Create(new VolumeKey('C'), TemporaryDirectoryPath, 4242).Apply(options));
        var source = SyntheticIndexSource.Create(new SyntheticMftProducer(_ =>
            [new SyntheticRow(5, ".", 5) { IsDirectory = true }, new SyntheticRow(7, "folder", 5) { IsDirectory = true }]));
        var path = Path.Combine(TemporaryDirectoryPath, "folder");
        Directory.CreateDirectory(path);
        FileEntry.Dependencies._openById = (_, _, _, mode) => DirectoryHandle.Open(path, mode);

        Assert.IsTrue(DirectArguments.TryParse(["open", "C", "--path", path], out var parsed, out var error), error);
        var result = await host.RunSourceAsync(parsed!, source, new VolumeKey('C'), CancellationToken.None);

        Assert.AreEqual(0, result);
        Assert.Contains("a directory: handle reports Directory", output.ToString());
    }

    [TestMethod]
    public void Run_PathThatIsNotIndexed_ReportsNoEntry()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run([.. Dump("open"), "--path", $"{DumpRoot}/missing.txt"]);

        Assert.AreEqual(1, result);
        Assert.Contains(line => line.StartsWith("Error: ", StringComparison.Ordinal) && line.Contains($"No entry at {DumpRoot}/missing.txt."), lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Run_DumpFileThatIsMissing_ReportsTheProducerFailure()
    {
        var lines = new List<string>();

        var result = HostOver(lines).Run(["scan", "D", "--source", "dump", "--dump-file", Path.Combine(TemporaryDirectoryPath, "absent.mft")]);

        Assert.AreEqual(1, result);
        Assert.Contains(line => line.StartsWith("Error: ", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
    }

    [TestMethod]
    public void Run_IncludeFreedOnADump_PrintsUsageAndReturnsTwoWithoutScanning()
    {
        var lines = new List<string>();
        var host = HostOver(lines);

        var result = host.Run([.. Dump("search"), "--include-freed"]);

        Assert.AreEqual(2, result);
        Assert.Contains(line => line.Contains("a dump never yields freed rows"), lines);
        Assert.Contains(line => line.StartsWith("Usage:", StringComparison.Ordinal), lines);
    }

    public TestContext TestContext { get; set; } = null!;
}
