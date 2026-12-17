namespace MFTLib.Index;

static class RootPathMatcher
{
    /// <summary>
    ///     Checks whether <paramref name="matchableRootDirectoryPath" /> is a valid prefix of
    ///     <paramref name="nativePath" />, returning the offset where the path below the root begins.
    ///     Windows separators compare equally throughout the prefix. A trailing separator on either
    ///     side is not significant, so a root of <c>T:\</c> matches <c>T:\Documents</c> and a root
    ///     of <c>/data/files</c> matches <c>/data/files/</c>.
    /// </summary>
    internal static bool TryMatch(RootKind kind, string? matchableRootDirectoryPath,
        string nativePath, ref string? foldedPath, out int rootLength)
    {
        if (nativePath.Length == 0 || matchableRootDirectoryPath is not { } trimmed)
        {
            rootLength = 0;
            return false;
        }

        var comparable = kind.ComparablePath(nativePath, ref foldedPath);
        if (trimmed.Length > nativePath.Length ||
            !comparable.AsSpan(0, trimmed.Length).Equals(trimmed, kind.Comparison))
        {
            rootLength = 0;
            return false;
        }

        if (nativePath.Length > trimmed.Length &&
            !kind.IsSeparator(nativePath[trimmed.Length]))
        {
            rootLength = 0;
            return false;
        }

        rootLength = trimmed.Length;
        return true;
    }
}
