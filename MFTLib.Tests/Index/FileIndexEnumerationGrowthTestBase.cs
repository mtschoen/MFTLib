using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The shared crowded tree of the enumeration growth cases, built before each case.</summary>
public abstract class FileIndexEnumerationGrowthTestBase : IndexTreeTestBase
{
    /// <summary>
    ///     The root holds sibling directories, so the first plan is the 4096-row minimum: 69,632 slots, whose name pool
    ///     of 1,671,168 bytes (about 1.59 MiB) holds about 3,330 names of 496 to 502 bytes each before it is exhausted,
    ///     while its row capacity easily holds 3500 files.
    /// </summary>
    protected const int FileCount = 3500;

    protected override bool SeedDocuments => false;

    [TestInitialize]
    public void Initialize()
    {
        var crowded1 = Path.Combine(TreeRoot, "crowded1");
        var crowded2 = Path.Combine(TreeRoot, "crowded2");
        Directory.CreateDirectory(crowded1);
        Directory.CreateDirectory(crowded2);
        // One non-ASCII character stores each name as UTF-16 (about 500 pool bytes) while staying within 255 UTF-16 units
        // and 255 UTF-8 bytes, the Windows and Linux name limits.
        var padding = ((char)0xE9).ToString() + new string('n', 246);
        Parallel.For(0, FileCount, number =>
        {
            var targetDir = number % 2 == 0 ? crowded1 : crowded2;
            File.WriteAllBytes(Path.Combine(targetDir, $"{padding}{number}"), []);
        });
    }

    public TestContext TestContext { get; set; } = null!;
}
