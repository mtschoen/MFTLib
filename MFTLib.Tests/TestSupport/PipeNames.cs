namespace MFTLib.Tests.TestSupport;

static class PipeNames
{
    /// <summary>A pipe name no other test, run or process shares: the prefix, a dash and a fresh GUID.</summary>
    public static string Unique(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N");
}
