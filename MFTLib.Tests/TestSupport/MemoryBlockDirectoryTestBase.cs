using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Owns one <see cref="MemoryBlockDirectory" /> for each test, the in-memory counterpart of
///     <see cref="TempDirectoryTestBase" /> for a class that builds blocks through <see cref="TestBlocks" /> without
///     testing the file store.
/// </summary>
[TestClass]
public abstract class MemoryBlockDirectoryTestBase : IDisposable
{
    readonly string _prefix;
    MemoryBlockDirectory? _directoryOwner;

    protected MemoryBlockDirectoryTestBase(string prefix) => _prefix = prefix;

    protected string TestDirectory => _directoryOwner!.Path;

    [TestInitialize]
    public void InitializeMemoryBlockDirectory() => _directoryOwner = new MemoryBlockDirectory(_prefix);

    [TestCleanup]
    public void CleanupMemoryBlockDirectory() => _directoryOwner?.Dispose();

    public void Dispose()
    {
        CleanupMemoryBlockDirectory();
        GC.SuppressFinalize(this);
    }
}
