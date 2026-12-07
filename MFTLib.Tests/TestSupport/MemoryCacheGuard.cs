using MFTLibTestExtensions;

namespace MFTLib.Tests.TestSupport;

/// <summary>Catches a test that wrote through the file system under a memory cache directory's name.</summary>
static class MemoryCacheGuard
{
    /// <summary>
    ///     Deletes a directory created at <paramref name="cache" />'s path and throws, so the test that created it fails
    ///     instead of leaving residue in the temporary directory.
    /// </summary>
    public static void RequireNothingOnDisk(MemoryCacheDirectory cache)
    {
        if (!Directory.Exists(cache.Path))
        {
            return;
        }

        Directory.Delete(cache.Path, recursive: true);
        throw new InvalidOperationException(
            $"The memory cache directory's name {cache.Path} was created on disk: the test bypassed the memory " +
            "cache. Pass its options through the fixture, or give the test a disk cache when the real file is its point.");
    }
}
