using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>An enumeration scan grows its block while the walk continues, until the whole tree fits.</summary>
[TestClass]
public sealed class FileIndexEnumerationGrowthTests : FileIndexEnumerationGrowthTestBase
{
    [TestMethod]
    public async Task Open_WithTheCacheDisabled_GrowsAPrivateBlockAndLeavesNoSiblingFile()
    {
        var diagnostics = new List<string>();
        var options = Fixture.Options() with { Diagnostics = diagnostics.Add, CacheMode = CacheMode.Disabled };

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        Assert.Contains(line => line.Contains("capacity exhausted", StringComparison.OrdinalIgnoreCase), diagnostics);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.IsFalse(index.Status.Block!.IsCapacityExhausted);
        Assert.AreEqual((uint)FileCount + 3, index.Status.Block!.LiveRowCount);
        Assert.IsNull(NamePoolIntegrity.Check(index.CurrentBlock!.Block));
        Assert.DoesNotContain(".growing-", index.CurrentBlock.Block.Path, StringComparison.Ordinal);
        Assert.AreEqual(OperatingSystem.IsWindows(), File.Exists(index.CurrentBlock.Block.Path),
            "Windows keeps a delete-on-close grown block's directory entry while it is open; other platforms unlink it at creation");
    }
}
