using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public class MftSkippedRecordCountTests
{
    [TestMethod]
    [DataRow(0L, 0u)]
    [DataRow(17L, 17u)]
    [DataRow((long)int.MaxValue, (uint)int.MaxValue)]
    [DataRow((long)uint.MaxValue, uint.MaxValue)]
    [DataRow((long)uint.MaxValue + 1, uint.MaxValue)]
    [DataRow(long.MaxValue, uint.MaxValue)]
    public void DumpAndLiveScanDiagnostic_SaturatesSkippedRecordCount(long count, uint expected)
    {
        Assert.AreEqual(expected, MftBlockScan.SaturateSkippedRecordCount(count));
    }
}
