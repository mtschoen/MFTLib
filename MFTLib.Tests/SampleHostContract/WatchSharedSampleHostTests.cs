using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.SampleHostContract;

// The shared contract against SampleProgram.Watch's copy of SampleHost, which gates its broker launch behind the same dialog.
[TestClass]
[DoNotParallelize]
public sealed class WatchSharedSampleHostTests : SharedSampleHostTests
{
    internal override SampleHostSubject CreateSubject(TextWriter output, TextReader input, FakeTimeProvider clock, Action elevated) =>
        new WatchSampleHostSubject(output, input, clock, elevated);

    [TestMethod]
    public void RootOpenedReporter_PrintsOneSelfDescribingLinePerReport()
    {
        using var output = new StringWriter();
        var reporter = new SampleProgram.Watch.SampleHost.RootOpenedReporter(output, 3);

        reporter.Report(new VolumeKey('D'));
        reporter.Report(new VolumeKey('C'));

        var lines = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.AreSequenceEqual(["D: opened (1 of 3 roots)", "C: opened (2 of 3 roots)"], lines);
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void Run_NoUserProfile_PrintsMessageAndReturnsTwo()
    {
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        var lines = new List<string>();
        var subject = new WatchSampleHostSubject(new LineCollectingWriter(lines), TextReader.Null, new FakeTimeProvider(), () => { });
        int result;
        try
        {
            Environment.SetEnvironmentVariable("HOME", " ");
            result = subject.Run(["cache"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", previousHome);
        }

        var all = string.Join(Environment.NewLine, lines);
        Assert.AreEqual(2, result, all);
        Assert.Contains(line => line.StartsWith("No user profile is available. Set --cache-directory.", StringComparison.Ordinal), lines, all);
    }
}
