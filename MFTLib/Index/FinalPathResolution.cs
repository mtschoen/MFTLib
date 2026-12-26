using MFTLib.NativeInterop;

namespace MFTLib.Index;

/// <summary>
///     What resolving a directory's final path produced: the path with every link followed, or the reason it could not
///     be read (the open then falls back to the path as named and reports the reason once).
/// </summary>
/// <param name="Path">The final path, or null when resolution failed.</param>
/// <param name="Failure">Why resolution failed, naming the platform error; null on success.</param>
internal readonly record struct FinalPathResolution(string? Path, string? Failure);

/// <summary>Resolves an existing directory to its final path, following junctions, symbolic links and mount points.</summary>
internal delegate FinalPathResolution FinalPathResolver(string directory);

/// <summary>The production <see cref="FinalPathResolver" />.</summary>
static class PlatformFinalPath
{
    /// <summary>
    ///     Windows opens the directory following links and reads its normalized DOS final path; elsewhere the C library
    ///     resolves every component. A refusal from the platform is a failed resolution, never an exception.
    /// </summary>
    internal static FinalPathResolution Resolve(string directory)
    {
        try
        {
            return OperatingSystem.IsWindows() ? ResolveOnWindows(directory) : ResolveWithRealPath(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or System.Security.SecurityException)
        {
            return new FinalPathResolution(null, $"{exception.Message} (error {exception.HResult & 0xFFFF})");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static FinalPathResolution ResolveOnWindows(string directory)
    {
        using var handle = HandleBoundFile.OpenDirectoryFollowingLinks(directory);
        return new FinalPathResolution(StripDosPrefix(HandleBoundFile.FinalPathOf(handle)), null);
    }

    static FinalPathResolution ResolveWithRealPath(string directory)
    {
        var resolved = PosixPath.RealPath(directory, out var error);
        return resolved is null
            ? new FinalPathResolution(null, $"realpath failed (error {error})")
            : new FinalPathResolution(resolved, null);
    }

    /// <summary>
    ///     The path that opens exactly the file or folder <paramref name="literalPath" /> spells: the path itself, or its
    ///     extended-length form when Windows normalization would rewrite it (a name ending in a space or a period) or
    ///     when it contains <c>~</c>: <see cref="Path.GetFullPath(string)" /> queries the file system to expand short
    ///     names in such a path, too costly to do for every folder a walk opens.
    ///     <see cref="StripDosPrefix" /> gives the literal path back.
    /// </summary>
    /// <param name="literalPath">
    ///     A full path as the file system spells it. A path that is not full, or already names a device
    ///     (<c>\\?\</c>, <c>\\.\</c>), is returned as it is.
    /// </param>
    internal static string ToHostPath(string literalPath)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(literalPath);
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(trimmed) || trimmed is ['\\', '\\', '?' or '.', '\\', ..] ||
            (!trimmed.Contains('~') && string.Equals(Path.GetFullPath(trimmed), trimmed, StringComparison.Ordinal)))
        {
            return trimmed;
        }

        return trimmed.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + trimmed[2..] : @"\\?\" + trimmed;
    }

    /// <summary>
    ///     Maps <c>\\?\C:\x</c> to <c>C:\x</c> and <c>\\?\UNC\server\share</c> to <c>\\server\share</c>. Any other
    ///     <c>\\?\</c> path (<c>\\?\Volume{...}\x</c>, <c>\\?\GLOBALROOT\x</c>) names nothing without its prefix and is kept.
    /// </summary>
    internal static string StripDosPrefix(string finalPath)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string dosPrefix = @"\\?\";
        if (finalPath.StartsWith(uncPrefix, StringComparison.Ordinal))
        {
            return @"\\" + finalPath[uncPrefix.Length..];
        }

        return finalPath.StartsWith(dosPrefix, StringComparison.Ordinal) &&
               finalPath.AsSpan(dosPrefix.Length) is [var letter, ':', '\\', ..] && char.IsAsciiLetter(letter)
            ? finalPath[dosPrefix.Length..]
            : finalPath;
    }
}
