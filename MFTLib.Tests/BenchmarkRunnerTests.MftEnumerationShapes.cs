using System.Globalization;
using System.Text.RegularExpressions;
using Benchmark;
using MFTLib.Index;
using MFTLib.Tests.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BenchmarkRunnerTests
{
    /// <summary>The blocks D4 lists as missing, spelled out so a rename in the benchmark fails here.</summary>
    internal static string[] MftEnumerationShapeBlocks =>
    [
        "mft-enumeration-rows-one-per-file",
        "mft-enumeration-rows-filtered", "mft-enumeration-rows-exact-name", "mft-enumeration-rows-subtree",
        "mft-enumeration-search-subtree", "mft-enumeration-search-all", "mft-enumeration-children-large",
        "mft-enumeration-exact-many",
        "mft-enumeration-small-index-search-1000", "mft-enumeration-small-index-rows-1000",
        "mft-enumeration-small-index-search-30000", "mft-enumeration-small-index-rows-30000",
        "mft-enumeration-small-index-search-32768", "mft-enumeration-small-index-rows-32768",
        "mft-enumeration-small-index-search-65536", "mft-enumeration-small-index-rows-65536",
        "mft-enumeration-small-index-search-65538", "mft-enumeration-small-index-rows-65538",
        "mft-enumeration-small-index-search-70000", "mft-enumeration-small-index-rows-70000"
    ];

    [TestMethod]
    public void MftEnumerationScenario_Catalogue_HasUniqueNames()
    {
        var scenarios = MftEnumerationScenario.MftEnumerationScenarios.Concat([MftEnumerationScenario.MftEnumerationExactMany])
            .Concat(MftEnumerationScenario.MftEnumerationSmallIndexScenarios).ToArray();

        Assert.AreEqual(scenarios.Length, scenarios.Distinct(StringComparer.Ordinal).Count());
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task MftEnumerationPasses_SmallIndexScenarios_InvokeQueryOneHundredTimesPerSample()
    {
        var dump = MftDumpFixture.WriteFile(_directory, MftDumpFixture.Build(1024, 16, MftDumpFixture.StandardRecords()));
        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            MftSource = MftIndexSources.FromMftDumpFile(dump, 'T')
        }, CancellationToken.None);
        var passes = MftEnumerationPasses.Prepare(index);

        uint searchCalls = 0;
        passes.Run(MftEnumerationScenario.SmallIndexScenario(MftEnumerationScenario.MftEnumerationSmallIndexSearchPrefix, 1_000),
            () => searchCalls++);
        Assert.AreEqual(MftEnumerationPasses.SmallIndexCallsPerSample, searchCalls);

        uint rowCalls = 0;
        passes.Run(MftEnumerationScenario.SmallIndexScenario(MftEnumerationScenario.MftEnumerationSmallIndexRowsPrefix, 1_000),
            () => rowCalls++);
        Assert.AreEqual(MftEnumerationPasses.SmallIndexCallsPerSample, rowCalls);
        var unknown = Assert.ThrowsExactly<ArgumentException>(() => passes.Run("bogus"));
        Assert.Contains("Unknown MFT walk row pass 'bogus'", unknown.Message);
    }

    [TestMethod]
    public async Task MftEnumerationPasses_RootOnlyIndex_AnchorsSubtreeAtTheRoot()
    {
        using var builder = new SyntheticBlockBuilder();
        builder.AddRoot(builder.DirectoryPath);
        builder.Complete(DateTime.UnixEpoch);
        await using var index = await FileIndex.OpenAsync(builder.Apply(new FileIndexOptions { CacheMode = CacheMode.ExistingOnly })
            .WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), builder.DirectoryPath,
                builder.VolumeSerial, ProducerKind.Walk)), CancellationToken.None);
        var passes = MftEnumerationPasses.Prepare(index);

        var result = passes.Run(MftEnumerationScenario.MftEnumerationSearchSubtree);

        Assert.AreEqual(1, result.Count);
    }

    internal static string BlockText(string output, string block)
    {
        var start = output.IndexOf($"--- {block} ---", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, start, block);
        var end = output.IndexOf("--- mft-", start + 1, StringComparison.Ordinal);
        return end < 0 ? output[start..] : output[start..end];
    }
}

[TestClass]
[TestCategory("DumpFile")]
public sealed class BenchmarkRunnerMftEnumerationSavedDumpTests
{
    [TestMethod]
    public async Task Run_MftEnumeration_SavedDump_CountsEveryShapeOnTheFixtureAndKeepsTheDump()
    {
        using var directory = new TempDirectory("benchmark-host");
        await using var outputWriter = new StringWriter();
        var runner = new BenchmarkRunner(outputWriter, new FakeTimeProvider(), BenchmarkRunnerTests.FixedMemoryAsync);
        var records = MftDumpFixture.StandardRecords();
        records[11] = new DumpRecord(".git", 5) { IsDirectory = true };
        records[12] = new DumpRecord("config", 11) { Size = 5 };
        records[13] = new DumpRecord("app.CONFIG.json", 6) { Size = 7 };
        records[14] = new DumpRecord("big.bin", 6) { Size = 200_000_000, NonResidentData = true };
        var dump = MftDumpFixture.WriteFile(directory.Path, MftDumpFixture.Build(1024, 16, records));

        Assert.AreEqual(0, await runner.RunAsync(["mft-enumeration", "--dump", dump, "--exact-many-records", "64",
            "--iterations", "1"]), outputWriter.ToString());

        var output = outputWriter.ToString();
        Assert.Contains("saved dump 'volume.mft': 16 records of 1024 bytes", output);
        // Records 0 to 14 give fifteen slots; eleven of them are in use with a name.
        Assert.MatchesRegex(@"Records: 16; Slots: 15; Live rows: 11\r?\n", output);
        Assert.MatchesRegex(@"--- mft-enumeration-exact-name ---\r?\n  Median: [0-9.]+ ms; Records: [0-9]+; Matches: 1\r?\n", output);
        Assert.MatchesRegex(@"--- mft-enumeration-substring-name ---\r?\n  Median: [0-9.]+ ms; Records: [0-9]+; Matches: 2\r?\n", output);
        Assert.IsTrue(File.Exists(dump), "A caller's dump is never deleted.");
        // Eleven live rows in record order; the first directory below the root, documents, owns six of them.
        AssertRowBlock(output, "mft-enumeration-rows", 11,
            "$MFT", ".", "documents", "Notes.txt", "Deep", "leaf.txt", "sizeless.bin", ".git", "config",
            "app.CONFIG.json", "big.bin");
        AssertRowBlock(output, "mft-enumeration-rows-filtered", 1, "big.bin");
        AssertRowBlock(output, "mft-enumeration-rows-exact-name", 1, ".git");
        AssertRowBlock(output, "mft-enumeration-rows-subtree", 6,
            "documents", "Notes.txt", "Deep", "leaf.txt", "app.CONFIG.json", "big.bin");
        AssertMatchBlock(output, "mft-enumeration-search-subtree", 6);
        AssertMatchBlock(output, "mft-enumeration-search-all", 11);
        // The root's children: $MFT, documents, sizeless.bin and .git; the root is not its own child.
        AssertMatchBlock(output, "mft-enumeration-children-large", 4);
        // Exact-many reads a generated dump of its own, so its count is the generator's, not the fixture's.
        Assert.MatchesRegex(@"--- mft-enumeration-exact-many ---\r?\n  Median: [0-9.]+ ms; Records: 64; Matches: [1-9][0-9]*; Above", output);
        Assert.Contains("Above 65536 (parallel candidate path): no", output);
        foreach (var block in BenchmarkRunnerTests.MftEnumerationShapeBlocks)
        {
            Assert.Contains($"--- {block} ---", output);
        }
    }

    static void AssertRowBlock(string output, string block, int rows, params string[] names)
    {
        long checksum = 0;
        foreach (var character in string.Concat(names))
        {
            checksum = unchecked(checksum * 31 + character);
        }

        Assert.Contains(string.Create(CultureInfo.InvariantCulture,
            $"; Rows: {rows}; Name checksum: {checksum}"), BenchmarkRunnerTests.BlockText(output, block), block);
    }

    static void AssertMatchBlock(string output, string block, int matches)
    {
        var text = BenchmarkRunnerTests.BlockText(output, block);
        Assert.Contains($"; Matches: {matches}", text, block);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public async Task Run_MftEnumeration_SmallIndexBlocks_ReportTheRealSlotsOfEachDump()
    {
        await using var outputWriter = new StringWriter();
        var runner = new BenchmarkRunner(outputWriter, new FakeTimeProvider(), BenchmarkRunnerTests.FixedMemoryAsync);

        Assert.AreEqual(0, await runner.RunAsync(["mft-enumeration", "--synthetic", "64",
            "--iterations", "1"]), outputWriter.ToString());

        var output = outputWriter.ToString();
        var exactMany = BenchmarkRunnerTests.BlockText(output, MftEnumerationScenario.MftEnumerationExactMany);
        var match = Regex.Match(exactMany, @"; Matches: ([0-9]+); Above 65536 \(parallel candidate path\): yes");
        Assert.IsTrue(match.Success, exactMany);
        Assert.IsGreaterThan(MftEnumerationScenario.MftEnumerationParallelCandidateThreshold,
            long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), exactMany);

        // Each small-index sample is one hundred calls, so the covered slots are one hundred times the dump's slots.
        Assert.MatchesRegex(@"--- mft-enumeration-small-index-rows-1000 ---\r?\n  Median: [0-9.]+ ms; Records: 100000; Rows: [1-9][0-9]*;", output);
        Assert.MatchesRegex(@"--- mft-enumeration-small-index-search-32768 ---\r?\n  Median: [0-9.]+ ms; Records: 3276800; Matches: [1-9][0-9]*\r?\n", output);
        Assert.MatchesRegex(@"--- mft-enumeration-small-index-rows-65536 ---\r?\n  Median: [0-9.]+ ms; Records: 6553600; Rows: [1-9][0-9]*;", output);
        Assert.AreEqual(Regex.Count(output, "small-index-rows-"), Regex.Count(output, "small-index-search-"));
    }
}
