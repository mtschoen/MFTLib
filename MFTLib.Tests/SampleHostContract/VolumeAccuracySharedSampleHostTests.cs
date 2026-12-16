using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.SampleHostContract;

// The shared contract against VolumeAccuracy's copy of SampleHost, which compiles the same source as the two samples and
// self-elevates a local scan as Direct does.
[TestClass]
[DoNotParallelize]
public sealed class VolumeAccuracySharedSampleHostTests : SharedSampleHostTests, IDisposable
{
    TempDirectory? _directory;

    // The base class's setup already builds a subject, before this class's own setup could run.
    string WorkingDirectory => (_directory ??= new TempDirectory("accuracy-notice-tests")).Path;

    [TestCleanup]
    public void DeleteDirectory() => _directory?.Dispose();

    public void Dispose() => DeleteDirectory();

    internal override SampleHostSubject CreateSubject(TextWriter output, TextReader input, FakeTimeProvider clock, Action elevated) =>
        new VolumeAccuracySampleHostSubject(output, input, WorkingDirectory, clock, elevated);
}
