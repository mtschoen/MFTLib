using System.Text;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Direct;

namespace MFTLib.Tests;

/// <summary>
///     What a user of the Direct sample is shown for the less common verb shapes over a synthetic dump (no elevation):
///     a tree or search anchored below the root, opening the root, long and control-character content, and the
///     entry point refusing a bad command line.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("DumpFile")]
public sealed class DirectVerbEdgeTests : IDisposable
{
    const string DumpRoot = "dump:/D";

    readonly TempDirectory _tempDirectory = new("mftlib-direct-edges", create: false);
    string _dumpFile = null!;

    [TestInitialize]
    public void Initialize()
    {
        var records = MftDumpFixture.StandardRecords();
        records[7] = records[7] with { Content = Encoding.UTF8.GetBytes(new string('x', 100)) };
        records[9] = records[9] with { Content = [0x41, 0x01, 0x42] };
        _dumpFile = MftDumpFixture.WriteFile(_tempDirectory.Path, MftDumpFixture.Build(1024, 16, records));
    }

    public void Dispose() => _tempDirectory.Dispose();

    List<string> Run(out int exitCode, params string[] arguments)
    {
        var lines = new List<string>();
        var host = new SampleHost(new LineCollectingWriter(lines), TextReader.Null, _tempDirectory.Path, new FakeTimeProvider())
        {
            _isElevated = () => throw new AssertFailedException("A dump run must not ask about elevation.")
        };
        exitCode = host.Run([.. arguments, "D", "--source", "dump", "--dump-file", _dumpFile]);
        return lines;
    }

    [TestMethod]
    public void Run_TreeFromAPathBelowTheRoot_StartsAtThatDirectoryAndOmitsTheRest()
    {
        var lines = Run(out var exitCode, "tree", "--path", $"{DumpRoot}/documents");

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, lines));
        Assert.AreEqual($"{DumpRoot}/documents", lines.First(line => line.StartsWith(DumpRoot, StringComparison.Ordinal)));
        Assert.Contains(line => line.Contains("Notes.txt", StringComparison.Ordinal), lines);
    }

    [TestMethod]
    public void Run_SearchAndLargestUnderADirectory_ListOnlyEntriesBelowIt()
    {
        var search = Run(out var searchExit, "search", "--under", $"{DumpRoot}/documents", "--files");
        var largest = Run(out var largestExit, "largest", "--under", $"{DumpRoot}/documents", "--count", "5");

        Assert.AreEqual(0, searchExit, string.Join(Environment.NewLine, search));
        Assert.AreEqual(0, largestExit, string.Join(Environment.NewLine, largest));
        foreach (var line in search.Concat(largest).Where(line => line.StartsWith(DumpRoot, StringComparison.Ordinal)))
        {
            StringAssert.StartsWith(line, $"{DumpRoot}/documents/");
        }

        Assert.Contains(line => line.Contains("Notes.txt", StringComparison.Ordinal), search);
        Assert.DoesNotContain(line => line.Contains("crlf", StringComparison.Ordinal), search);
    }

    [TestMethod]
    public void Run_OpenOfTheRootDirectory_DescribesItWithNoParentAndReportsItCannotBeOpened()
    {
        var lines = Run(out var exitCode, "open", "--path", DumpRoot);

        Assert.AreEqual(1, exitCode);
        Assert.Contains(line => line.Contains(", parent ,", StringComparison.Ordinal), lines, string.Join(Environment.NewLine, lines));
        Assert.Contains(line => line.StartsWith("Error: ", StringComparison.Ordinal), lines);
    }

    [TestMethod]
    public void Run_ContentLongerThanThePreview_ShowsTheFirstBytesWithAnEllipsisButTheFullSize()
    {
        var lines = Run(out var exitCode, "content", "--path", $"{DumpRoot}/documents/Notes.txt");

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, lines));
        Assert.Contains($"{DumpRoot}/documents/Notes.txt: Returned, 100 bytes", lines);
        Assert.Contains($"  hex: {string.Concat(Enumerable.Repeat("78", 64))}...", lines);
        Assert.Contains($"  text: {new string('x', 64)}", lines);
    }

    [TestMethod]
    public void Run_ContentWithAControlCharacter_IsNamedBinaryNotPrintedAsText()
    {
        var lines = Run(out var exitCode, "content", "--path", $"{DumpRoot}/documents/Deep/leaf.txt");

        Assert.AreEqual(0, exitCode, string.Join(Environment.NewLine, lines));
        Assert.Contains("  hex: 410142", lines);
        Assert.Contains("  text: <binary>", lines);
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
}
