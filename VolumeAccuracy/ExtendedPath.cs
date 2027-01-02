namespace VolumeAccuracy;

/// <summary>
///     Windows trims a trailing space or dot from the names in a path before it opens it, so <c>leaf </c> reads as its
///     sibling <c>leaf</c>. The extended-length form skips that normalization and reaches every name as it is on disk.
/// </summary>
internal static class ExtendedPath
{
    const string Prefix = @"\\?\";

    // Drive paths only: a UNC or device path already says how it wants to be read.
    internal static string Of(string path) =>
        OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
            ? Prefix + path
            : path;
}
