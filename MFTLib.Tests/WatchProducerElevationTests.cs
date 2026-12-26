using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SampleProgram.Watch;

namespace MFTLib.Tests;

// Every Watch verb crossed with every --producer value, through the parser and the elevation gate of an unelevated run.
[TestClass]
[DoNotParallelize]
public sealed class WatchProducerElevationTests
{
    // One letter per producer, in this order: none given, automatic, mft, walk.
    // E needs elevation, O runs without it, R is a usage error.
    static readonly string?[] Producers = [null, "automatic", "mft", "walk"];

    [TestMethod]
    [DataRow("scan", "EEEO")]
    [DataRow("rescan", "EEEO")]
    [DataRow("watch", "EEER")]
    [DataRow(null, "EEER")]
    [DataRow("journal", "EEER")]
    [DataRow("cache", "ORRR")]
    [DataRow("elevation-status", "ORRR")]
    public void Run_EveryVerbAndProducer_ElevatesRunsOrRefuses(string? verb, string outcomes)
    {
        for (var index = 0; index < Producers.Length; index++)
        {
            string[] arguments =
            [
                .. verb is null ? Array.Empty<string>() : [verb],
                "C",
                .. Producers[index] is { } producer ? ["--producer", producer] : Array.Empty<string>()
            ];
            foreach (var unattended in new[] { false, true })
            {
                AssertOutcome(arguments, unattended, outcomes[index]);
            }
        }
    }

    [TestMethod]
    [DataRow(new[] { "watch", "C", "--producer", "WALK" }, "watch cannot use --producer walk: a walked root has no live watch. Use --producer automatic or mft.")]
    [DataRow(new[] { "C", "--producer", "walk", "--prune-name", "bin" }, "watch cannot use --producer walk: a walked root has no live watch. Use --producer automatic or mft.")]
    [DataRow(new[] { "journal", "C", "--producer", "walk" }, "journal cannot use --producer walk: a walked root has no USN journal to read or resize.")]
    [DataRow(new[] { "journal", "C", "--producer", "walk", "--maximum-recommended" }, "journal cannot use --producer walk: a walked root has no USN journal to read or resize.")]
    [DataRow(new[] { "journal", "C", "--producer", "walk", "--maximum-size", "64", "--allocation-delta", "8" }, "journal cannot use --producer walk: a walked root has no USN journal to read or resize.")]
    public void TryParse_WalkOnAVerbThatNeedsTheMft_IsRefusedWithItsReason(string[] arguments, string expected)
    {
        Assert.IsFalse(WatchArguments.TryParse(arguments, out var parsed, out var error));

        Assert.AreEqual(expected, error);
        Assert.IsNull(parsed);
    }

    static void AssertOutcome(string[] arguments, bool unattended, char outcome)
    {
        using var environment = new UnattendedEnvironmentScope(unattended ? "1" : null);
        var lines = new List<string>();
        var host = new SampleHost(new LineCollectingWriter(lines), TextReader.Null, new FakeTimeProvider())
        {
            _isElevated = () => false
        };
        WatchNoticeSupport.AcknowledgeDeliberately(host);
        var acknowledge = host._messageBox;
        var dialogs = 0;
        host._messageBox = (owner, text, caption, type) =>
        {
            dialogs++;
            return acknowledge(owner, text, caption, type);
        };
        var runs = 0;

        var result = host.Run(arguments, [], _ =>
        {
            runs++;
            return 0;
        });

        var (expectedResult, expectedRuns, expectedDialogs) = outcome switch
        {
            'O' => (0, 1, 0),
            'E' => unattended ? (1, 0, 0) : (0, 1, 1),
            _ => (2, 0, 0)
        };
        var context = $"{string.Join(' ', arguments)}, unattended {unattended}: {string.Join(Environment.NewLine, lines)}";
        Assert.AreEqual(expectedResult, result, context);
        Assert.AreEqual(expectedRuns, runs, context);
        Assert.AreEqual(expectedDialogs, dialogs, context);
    }
}
