namespace SampleProgram.Watch;

partial class SampleHost
{
    internal static string CacheDirectoryFromLocalApplicationData(string? localApplicationDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(localApplicationDataDirectory))
        {
            throw new ArgumentException("No local application data directory is available. Set --cache-directory.", nameof(localApplicationDataDirectory));
        }

        return Path.Combine(localApplicationDataDirectory, "MFTLib.Sample.Watch", "cache");
    }
}
