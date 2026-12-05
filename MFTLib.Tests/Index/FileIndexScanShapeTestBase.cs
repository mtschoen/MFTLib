using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The temporary roots and cache directory the scan shape cases build their blocks in.</summary>
public abstract class FileIndexScanShapeTestBase : IDisposable
{
    private protected static readonly DateTime Moment = new(2026, 10, 18, 0, 0, 0, DateTimeKind.Utc);
    TempDirectory _directoryOwner = null!;
    string _directory = null!;

    public TestContext TestContext { get; set; } = null!;

    private protected string RootA => Path.Combine(_directory, "a");
    private protected string RootB => Path.Combine(_directory, "b");
    private protected string Cache => Path.Combine(_directory, "cache");

    [TestInitialize]
    public void Initialize()
    {
        _directoryOwner = new TempDirectory("mftlib-scan-shape");
        _directory = _directoryOwner.Path;
        foreach (var root in new[] { RootA, RootB })
        {
            Directory.CreateDirectory(Path.Combine(root, "build", "output"));
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            File.WriteAllText(Path.Combine(root, "build", "output", "app.dll"), "x");
        }
    }

    [TestCleanup]
    public void Cleanup()
    {
        _directoryOwner.Dispose();
    }

    public void Dispose()
    {
        Cleanup();
        GC.SuppressFinalize(this);
    }

    private protected static bool RecordedWrongScanShape(List<string> diagnostics)
    {
        lock (diagnostics)
        {
            return diagnostics.Any(line => line.Contains("cache validation failed: WrongScanShape", StringComparison.Ordinal));
        }
    }
}
