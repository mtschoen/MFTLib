using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using MFTLib.NativeInterop;

namespace MFTLib.Index;

/// <summary>
///     How walk roots walk their tree. A pruned directory is written as a row, like any other
///     entry, but its children are not walked. The walk's root directory is never pruned. Hidden and system
///     entries are walked unless a rule prunes them, and a reparse point is always recorded and never
///     entered. MFT volumes ignore these options. A cached walk block records the options that
///     shaped it, so a writing warm start under different options discards the block and scans again, while a
///     <see cref="CacheMode.ExistingOnly" /> open leaves it in place and fails the root.
/// </summary>
public sealed record DirectoryWalkOptions
{
    /// <summary>
    ///     Directory names that are recorded but not entered, compared with the root's path comparison:
    ///     ignoring case on Windows, ordinal elsewhere. <see cref="FileIndex.OpenAsync" /> rejects a null
    ///     collection and a null, blank, separator-containing or unpaired-surrogate name.
    /// </summary>
    public IReadOnlyCollection<string> PrunedDirectoryNames { get; init; } = [];

    /// <summary>
    ///     Regular expressions matched against each directory name. A directory whose name matches any
    ///     pattern is recorded but not entered; the walk's root directory is never pruned. Each <see cref="Regex" />
    ///     carries its own <see cref="RegexOptions" /> and match timeout rather than using the root's path
    ///     comparison. <see cref="FileIndex.OpenAsync" /> rejects a null collection and a null element.
    /// </summary>
    public IReadOnlyCollection<Regex> PrunedDirectoryNamePatterns { get; init; } = [];

    /// <summary>
    ///     Fully qualified directory paths that are recorded but not entered. A directory is pruned when its
    ///     full path equals one of these once separators, relative segments, a trailing separator and
    ///     existing 8.3 names are resolved, so everything beneath it is skipped too. Names compare as spelled: on Windows <c>C:\x\dir </c> with its final
    ///     space prunes that folder, not its sibling <c>dir</c>, with or without the extended-length prefix
    ///     (<c>\\?\C:\x\dir </c>).
    ///     Existing 8.3 names are expanded with or without that prefix, for both the configured root and pruned paths.
    ///     A path written with that prefix otherwise stays as written apart from a trailing separator: its relative
    ///     segments and forward slashes are not resolved.
    ///     For an aliased root, a path at or under the configured root is rebased onto the resolved root;
    ///     a path outside the configured root has no effect. <see cref="FileIndex.OpenAsync" />
    ///     rejects a null collection and a null, blank, relative or unpaired-surrogate path.
    /// </summary>
    public IReadOnlyCollection<string> PrunedDirectoryPaths { get; init; } = [];

    /// <summary>
    ///     A directory carrying any of these attributes is recorded but not entered. On Unix, .NET reports
    ///     <see cref="FileAttributes.Hidden" /> for dot names. <see cref="FileIndex.OpenAsync" /> rejects
    ///     <see cref="FileAttributes.Directory" />, which would prune every directory, and
    ///     <see cref="FileAttributes.ReparsePoint" />, which is never entered already.
    /// </summary>
    public FileAttributes PrunedDirectoryAttributes { get; init; }

    /// <summary>When true, a directory whose name starts with '.' is recorded but not entered, on every platform.</summary>
    public bool PruneDotDirectories { get; init; }

    /// <summary>
    ///     Rejects options the walk cannot honour and returns a private copy of the caller's collections, so the
    ///     index never re-evaluates or shares them.
    /// </summary>
    /// <param name="walk">The options from <see cref="FileIndexOptions.DirectoryWalk" />.</param>
    /// <returns>The admitted copy.</returns>
    /// <exception cref="ArgumentException">An option is null or invalid.</exception>
    internal static DirectoryWalkOptions Admit(DirectoryWalkOptions? walk)
    {
        if (walk is null)
        {
            throw new ArgumentException("FileIndexOptions.DirectoryWalk must not be null.", nameof(walk));
        }

        const FileAttributes refused = FileAttributes.Directory | FileAttributes.ReparsePoint;
        if ((walk.PrunedDirectoryAttributes & refused) != 0)
        {
            throw new ArgumentException(
                "DirectoryWalkOptions.PrunedDirectoryAttributes must not contain Directory or ReparsePoint.", nameof(walk));
        }

        return walk with
        {
            PrunedDirectoryNames = AdmitNames(walk.PrunedDirectoryNames),
            PrunedDirectoryNamePatterns = AdmitPatterns(walk.PrunedDirectoryNamePatterns),
            PrunedDirectoryPaths = AdmitPaths(walk.PrunedDirectoryPaths)
        };
    }

    /// <summary>
    ///     The admitted pruned paths at or under <paramref name="configuredRoot" />, resolved alongside
    ///     <paramref name="configuredRoot" /> against the current file system and rebased onto the resolved
    ///     <paramref name="rootDirectory" /> so an alias root keeps the consumer's configured-root paths.
    /// </summary>
    /// <param name="configuredRoot">The root key the consumer configured.</param>
    /// <param name="rootDirectory">The root's resolved directory.</param>
    /// <returns>The rebased paths that can affect the root, in the admitted order.</returns>
    internal string[] PathsWithin(RootKey configuredRoot, string rootDirectory)
    {
        var root = NormalizePath(rootDirectory);
        // Compared without the extended-length prefix, so a path as named and the same path as rendered both match.
        var configured = PlatformFinalPath.StripDosPrefix(
            configuredRoot.IsVolume ? root : ResolveLiterally(configuredRoot.ToString()));
        var configuredWithSeparator = Path.EndsInDirectorySeparator(configured) ? configured : configured + Path.DirectorySeparatorChar;
        var comparison = DirectoryPathPolicy.Comparison;
        return [.. PrunedDirectoryPaths
            .Select(path => PlatformFinalPath.StripDosPrefix(ResolveLiterally(path)))
            .Where(path => string.Equals(path, configured, comparison) || path.StartsWith(configuredWithSeparator, comparison))
            .Select(path => path.Length <= configuredWithSeparator.Length
                ? root
                : Path.Join(root, path.AsSpan(configuredWithSeparator.Length)))];
    }

    /// <summary>
    ///     Resolves <paramref name="path" /> against the current directory and drops a trailing separator other than a
    ///     volume root's, so two spellings of one directory compare equal.
    /// </summary>
    internal static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    ///     <see cref="NormalizePath" /> for a path whose names must stay as spelled: on Windows it resolves separators,
    ///     relative segments and existing 8.3 names, and keeps the spaces and periods that
    ///     <see cref="Path.GetFullPath(string)" /> drops. With the extended-length prefix, existing 8.3 names are
    ///     expanded but relative segments and forward slashes stay literal.
    /// </summary>
    static string ResolveLiterally(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return NormalizePath(path);
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var trimmed = Path.TrimEndingDirectorySeparator(path);
            return trimmed.Contains('~') ? ExpandExtendedShortNames(trimmed) : trimmed;
        }

        var fullPath = Path.GetFullPath(path);
        if (string.Equals(fullPath, path, StringComparison.Ordinal) && !path.Contains('~'))
        {
            return Path.TrimEndingDirectorySeparator(fullPath);
        }

        var root = Path.GetPathRoot(path.AsSpan()).ToString();
        var names = new List<string>();
        foreach (var name in path[root.Length..].Split(SeparatorCharacters, StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == "..")
            {
                names.RemoveRange(Math.Max(0, names.Count - 1), Math.Min(1, names.Count));
            }
            else if (name != ".")
            {
                names.Add(name);
            }
        }

        var resolved = Path.GetFullPath(root);
        foreach (var name in names)
        {
            resolved = Path.Join(resolved, name);
            if (name.Contains('~') &&
                HandleBoundFile.LongPathOf(PlatformFinalPath.ToHostPath(resolved)) is { } longPath)
            {
                resolved = PlatformFinalPath.StripDosPrefix(longPath);
            }
        }

        return Path.TrimEndingDirectorySeparator(resolved);
    }

    [SupportedOSPlatform("windows")]
    static string ExpandExtendedShortNames(string path)
    {
        var root = Path.GetPathRoot(path.AsSpan()).ToString();
        if (root.Length == 0 || root.Length >= path.Length)
        {
            return path;
        }

        var remainder = path.AsSpan(root.Length);
        if (!root.EndsWith('\\') && remainder[0] == '\\')
        {
            remainder = remainder[1..];
        }

        var resolved = root;
        foreach (var segment in remainder.ToString().Split('\\'))
        {
            if (!resolved.EndsWith('\\'))
            {
                resolved += '\\';
            }

            resolved += segment;
            if (segment.Contains('~') && HandleBoundFile.LongPathOf(resolved) is { } longPath)
            {
                resolved = longPath;
            }
        }

        return resolved;
    }

    static string[] AdmitNames(IReadOnlyCollection<string>? names)
    {
        if (names is null)
        {
            throw new ArgumentException("DirectoryWalkOptions.PrunedDirectoryNames must not be null.", nameof(names));
        }

        var copy = new List<string>(names.Count);
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(SeparatorCharacters) >= 0)
            {
                throw new ArgumentException(
                    $"DirectoryWalkOptions.PrunedDirectoryNames entry '{name}' must be a nonblank name without a directory separator.",
                    nameof(names));
            }

            if (!WellFormedText.IsWellFormed(name))
            {
                throw new ArgumentException(
                    "DirectoryWalkOptions.PrunedDirectoryNames must not contain an entry with an unpaired surrogate.",
                    nameof(names));
            }

            copy.Add(name);
        }

        return [.. copy];
    }

    static Regex[] AdmitPatterns(IReadOnlyCollection<Regex>? patterns)
    {
        if (patterns is null)
        {
            throw new ArgumentException("DirectoryWalkOptions.PrunedDirectoryNamePatterns must not be null.",
                nameof(patterns));
        }

        var copy = new List<Regex>(patterns.Count);
        foreach (var pattern in patterns)
        {
            if (pattern is null)
            {
                throw new ArgumentException("DirectoryWalkOptions.PrunedDirectoryNamePatterns must not contain null.",
                    nameof(patterns));
            }

            copy.Add(pattern);
        }

        return [.. copy];
    }

    static string[] AdmitPaths(IReadOnlyCollection<string>? paths)
    {
        if (paths is null)
        {
            throw new ArgumentException("DirectoryWalkOptions.PrunedDirectoryPaths must not be null.", nameof(paths));
        }

        var copy = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException(
                    $"DirectoryWalkOptions.PrunedDirectoryPaths entry '{path}' must be a fully qualified path.", nameof(paths));
            }

            if (!WellFormedText.IsWellFormed(path))
            {
                throw new ArgumentException(
                    "DirectoryWalkOptions.PrunedDirectoryPaths must not contain an entry with an unpaired surrogate.",
                    nameof(paths));
            }

            copy.Add(path);
        }

        return [.. copy];
    }

    static readonly char[] SeparatorCharacters =
        Path.DirectorySeparatorChar == Path.AltDirectorySeparatorChar
            ? [Path.DirectorySeparatorChar]
            : [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
}
