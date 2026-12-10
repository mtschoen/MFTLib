using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A directory tree held in memory that an enumeration walk reads instead of the file system. The tree's root
///     names no directory on the disk: a test that wants the real file system's behavior (attributes, reparse points,
///     long or non-ASCII names, change notifications) builds a real tree instead. Pruning, scheduling and
///     buffering stay the walk's own; only the directory read is replaced. Safe for concurrent reads while a test edits it.
/// </summary>
sealed class MemoryDirectoryTree : IDirectorySource
{
    /// <summary>The last-write time of every entry that a test does not give one.</summary>
    public static readonly DateTime DefaultLastWriteTimeUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    readonly Lock _gate = new();
    readonly Node _root;
    readonly string _rootPath;
    readonly Dictionary<string, Exception> _faults = new(DirectoryWalkOptions.PathComparer);

    /// <summary>A tree rooted at a unique temp-style path that is never created on the disk.</summary>
    public static MemoryDirectoryTree CreateUnique() =>
        new(Path.Join(Path.GetTempPath(), $"mftlib-memory-tree-{Guid.NewGuid():N}"));

    public MemoryDirectoryTree(string rootPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);
        _rootPath = Normalize(rootPath);
        _root = new Node(FileAttributes.Directory, 0, DefaultLastWriteTimeUtc);
    }

    public string RootPath => _rootPath;

    /// <summary>Adds the directory at <paramref name="path" />, and any missing directories above it.</summary>
    public void AddDirectory(string path, FileAttributes attributes = default, DateTime? lastWriteTimeUtc = null)
    {
        lock (_gate)
        {
            Add(path, FileAttributes.Directory | attributes, 0, lastWriteTimeUtc ?? DefaultLastWriteTimeUtc);
        }
    }

    /// <summary>Adds the directory at <paramref name="path" /> with an unknown last-write time.</summary>
    public void AddDirectoryWithUnknownLastWriteTime(string path, FileAttributes attributes = default)
    {
        lock (_gate)
        {
            Add(path, FileAttributes.Directory | attributes, 0, lastWriteTimeUtc: null);
        }
    }

    /// <summary>Adds the file at <paramref name="path" />, and any missing directories above it; an existing file is replaced.</summary>
    public void AddFile(string path, long length = 0, FileAttributes attributes = FileAttributes.Normal,
        DateTime? lastWriteTimeUtc = null)
    {
        lock (_gate)
        {
            Add(path, attributes, length, lastWriteTimeUtc ?? DefaultLastWriteTimeUtc);
        }
    }

    /// <summary>Adds the file at <paramref name="path" /> with an unknown last-write time.</summary>
    public void AddFileWithUnknownLastWriteTime(string path, long length = 0,
        FileAttributes attributes = FileAttributes.Normal)
    {
        lock (_gate)
        {
            Add(path, attributes, length, lastWriteTimeUtc: null);
        }
    }

    /// <summary>Removes the entry at <paramref name="path" /> and everything under it; false when there is none.</summary>
    public bool Remove(string path)
    {
        lock (_gate)
        {
            var segments = Segments(path);
            if (segments.Length == 0 || Find(segments[..^1]) is not { Children: { } children })
            {
                return false;
            }

            return children.Remove(segments[^1]);
        }
    }

    /// <summary>Makes every read of the directory at <paramref name="path" /> throw <paramref name="fault" /> before any entry.</summary>
    public void FailRead(string path, Exception fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        lock (_gate)
        {
            _faults[Normalize(path)] = fault;
        }
    }

    public void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer
    {
        (string Name, Node Node)[] entries;
        lock (_gate)
        {
            if (_faults.TryGetValue(Normalize(path), out var fault))
            {
                throw fault;
            }

            var directory = TrySegments(path) is { } segments ? Find(segments) : null;
            if (directory?.Children is not { } children)
            {
                throw new DirectoryNotFoundException($"Could not find a part of the path '{path}'.");
            }

            entries = [.. children.Select(child => (child.Key, child.Value))];
        }

        var next = 0;
        while (true)
        {
            consumer.BeforeAdvance();
            if (next == entries.Length)
            {
                return;
            }

            var (name, node) = entries[next++];
            DateTimeOffset? lastWriteTimeUtc = node.LastWriteTimeUtc is { } known ? new DateTimeOffset(known) : null;
            consumer.Accept(new DirectoryEntry(name, node.Children is not null, node.Attributes, node.Length,
                lastWriteTimeUtc));
        }
    }

    public bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime lastWriteTimeUtc)
    {
        lock (_gate)
        {
            if (_faults.TryGetValue(Normalize(path), out var fault))
            {
                throw fault;
            }

            if (TrySegments(path) is { } segments && Find(segments) is { Children: not null } directory)
            {
                attributes = directory.Attributes;
                lastWriteTimeUtc = directory.LastWriteTimeUtc
                    ?? throw new ArgumentOutOfRangeException(nameof(lastWriteTimeUtc), "Not a valid Win32 FileTime.");
                return true;
            }
        }

        attributes = default;
        lastWriteTimeUtc = default;
        return false;
    }

    void Add(string path, FileAttributes attributes, long length, DateTime? lastWriteTimeUtc)
    {
        var segments = Segments(path);
        if (segments.Length == 0)
        {
            throw new ArgumentException("The tree's root is fixed; add entries beneath it.", nameof(path));
        }

        var directory = _root;
        foreach (var segment in segments[..^1])
        {
            if (!directory.Children!.TryGetValue(segment, out var next))
            {
                next = new Node(FileAttributes.Directory, 0, DefaultLastWriteTimeUtc);
                directory.Children[segment] = next;
            }

            directory = next.Children is null
                ? throw new ArgumentException($"'{segment}' is a file, not a directory.", nameof(path))
                : next;
        }

        directory.Children![segments[^1]] = new Node(attributes, length, lastWriteTimeUtc);
    }

    Node? Find(string[] segments)
    {
        var node = _root;
        foreach (var segment in segments)
        {
            if (node.Children is null || !node.Children.TryGetValue(segment, out var next))
            {
                return null;
            }

            node = next;
        }

        return node;
    }

    string[] Segments(string path) =>
        TrySegments(path) ?? throw new ArgumentException($"'{path}' is outside the tree rooted at '{_rootPath}'.", nameof(path));

    /// <summary>The names from the root down to <paramref name="path" />, or null when it is outside the tree: a read of such a path finds no directory, as on a file system.</summary>
    string[]? TrySegments(string path)
    {
        var relative = Path.GetRelativePath(_rootPath, Normalize(path));
        if (relative == ".")
        {
            return [];
        }

        if (Path.IsPathRooted(relative))
        {
            return null;
        }

        var segments = relative.Split(Path.DirectorySeparatorChar);
        return segments[0] == ".." ? null : segments;
    }

    static string Normalize(string path) => DirectoryWalkOptions.NormalizePath(path);

    sealed class Node(FileAttributes attributes, long length, DateTime? lastWriteTimeUtc)
    {
        public FileAttributes Attributes { get; } = attributes;
        public long Length { get; } = length;
        public DateTime? LastWriteTimeUtc { get; } = lastWriteTimeUtc;

        /// <summary>The entries of a directory, by name; null for a file.</summary>
        public Dictionary<string, Node>? Children { get; } =
            (attributes & FileAttributes.Directory) != 0 ? new Dictionary<string, Node>(DirectoryWalkOptions.PathComparer) : null;
    }
}
