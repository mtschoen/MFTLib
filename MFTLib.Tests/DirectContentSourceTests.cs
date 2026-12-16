using MFTLib.Tests.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Direct;

namespace MFTLib.Tests;

/// <summary>
///     What the Direct sample's <c>content</c> verb tells the user when the source cannot give content: a source with
///     no record reader says so and succeeds, and a reader that fails stops the verb with the cause attached.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class DirectContentSourceTests : IDisposable
{
    const string NotesPath = "dump:/D/documents/Notes.txt";

    readonly TempDirectory _directory = new("mftlib-direct-content-source");

    public void Dispose() => _directory.Dispose();

    static DirectArguments Parse()
    {
        Assert.IsTrue(DirectArguments.TryParse(["content", "D", "--path", NotesPath, "--source", "dump", "--dump-file", "unused.mft"],
            out var parsed, out var error), error);
        return parsed!;
    }

    SampleHost Host(List<string> lines) =>
        new(new LineCollectingWriter(lines), TextReader.Null, _directory.Path, new FakeTimeProvider())
        {
            _isElevated = () => throw new AssertFailedException("A dump run must not ask about elevation.")
        };

    [TestMethod]
    public async Task Content_FromASourceWithNoRecordReader_SaysSoAndSucceeds()
    {
        var lines = new List<string>();

        var exitCode = await Host(lines).RunSourceAsync(Parse(), InlineContentIndexes.Source(reader: null), null, CancellationToken.None);

        Assert.AreEqual(0, exitCode);
        Assert.Contains($"{NotesPath}: this source cannot read file content from the MFT.", lines, string.Join(Environment.NewLine, lines));
        Assert.DoesNotContain(line => line.StartsWith("  hex:", StringComparison.Ordinal), lines);
    }

    [TestMethod]
    public async Task Content_WhenTheReaderAnswersNoEntry_StopsInsteadOfAcceptingAResult()
    {
        var reader = new ScriptedInlineContentReader { AnswerOrder = _ => [] };

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            Host([]).RunSourceAsync(Parse(), InlineContentIndexes.Source(reader), null, CancellationToken.None));

        Assert.Contains("The read answered position -1 for the one entry it was given.", failure.Message);
    }

    [TestMethod]
    public async Task Content_WhenTheReaderFails_StopsWithTheEntryAndTheCause()
    {
        var cause = new IOException("The volume cannot be read.");
        var reader = new ScriptedInlineContentReader { Before = _ => Task.FromException(cause) };

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            Host([]).RunSourceAsync(Parse(), InlineContentIndexes.Source(reader), null, CancellationToken.None));

        Assert.AreEqual($"Reading {NotesPath} failed.", failure.Message);
        Assert.AreSame(cause, failure.InnerException);
    }
}
