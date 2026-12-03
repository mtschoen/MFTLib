using System.IO.Enumeration;

namespace SampleProgram.Direct;

/// <summary>
///     The independent side of the accuracy verb: a plain recursive listing through the platform's directory
///     enumeration, sharing no code with MFTLib. It skips no attributes (hidden and system entries are listed), never
///     descends into a reparse point (a junction or symbolic link would lead off the volume or loop), fails when the
///     root itself cannot be listed, and records each child directory it cannot list instead of skipping it silently.
/// </summary>
internal static class DirectoryWalk
{
    static readonly EnumerationOptions ListingOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        MatchType = MatchType.Win32
    };

    internal static WalkSnapshot Run(string rootPath, CancellationToken cancellationToken) =>
        Run(rootPath, List, cancellationToken);

    internal static WalkSnapshot Run(string rootPath, Func<string, List<WalkEntry>> listDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = new List<WalkEntry>();
        var inaccessible = new List<InaccessibleDirectory>();
        var pending = new Stack<string>();
        AddChildren(listDirectory(rootPath), entries, pending);
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryList(directory, listDirectory, out var children, out var reason))
            {
                inaccessible.Add(new InaccessibleDirectory(directory, reason));
                continue;
            }

            AddChildren(children, entries, pending);
        }

        return new WalkSnapshot(entries, inaccessible);
    }

    static void AddChildren(List<WalkEntry> children, List<WalkEntry> entries, Stack<string> pending)
    {
        foreach (var child in children)
        {
            entries.Add(child);
            if (child is { IsDirectory: true, IsReparsePoint: false })
            {
                pending.Push(child.Path);
            }
        }
    }

    internal static List<WalkEntry> List(string directory) =>
        [.. new FileSystemEnumerable<WalkEntry>(directory, ToWalkEntry, ListingOptions)];

    // One child directory's listing, whole or not at all: a listing that fails part way reports the directory as
    // inaccessible, so its children are counted as unverified rather than half compared.
    static bool TryList(string directory, Func<string, List<WalkEntry>> listDirectory, out List<WalkEntry> children, out string reason)
    {
        try
        {
            children = listDirectory(directory);
            reason = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
        {
            children = [];
            reason = $"{exception.GetType().Name}: {exception.Message}";
            return false;
        }
    }

    static WalkEntry ToWalkEntry(ref FileSystemEntry entry)
    {
        return new WalkEntry(entry.ToFullPath(), entry.IsDirectory, entry.IsDirectory ? 0 : entry.Length, entry.Attributes,
            entry.LastWriteTimeUtc.UtcDateTime);
    }
}
