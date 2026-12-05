using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>Owns one created temporary directory for each test; a derived cleanup runs before it is deleted.</summary>
[TestClass]
public abstract class TempDirectoryTestBase : IDisposable
{
    readonly string _prefix;
    TempDirectory? _directoryOwner;

    protected TempDirectoryTestBase(string prefix) => _prefix = prefix;

    protected string TestDirectory => _directoryOwner!.Path;

    [TestInitialize]
    public void InitializeTempDirectory() => _directoryOwner = new TempDirectory(_prefix);

    [TestCleanup]
    public void CleanupTempDirectory() => _directoryOwner?.Dispose();

    public void Dispose()
    {
        CleanupTempDirectory();
        GC.SuppressFinalize(this);
    }
}
