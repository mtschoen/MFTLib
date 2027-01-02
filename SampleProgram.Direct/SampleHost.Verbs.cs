using System.Globalization;
using MFTLib.Index;

namespace SampleProgram.Direct;

partial class SampleHost
{
    Task<int> RunVerbAsync(DirectArguments parsed, CancellationToken cancellationToken)
    {
        var source = CreateSource(parsed);
        RootKey? root = parsed.Source is SourceKind.Dump ? null : parsed.Volume;
        return RunSourceAsync(parsed, source, root, cancellationToken);
    }

    /// <summary>Opens the index and runs the verb; the result is the exit code.</summary>
    internal async Task<int> RunSourceAsync(DirectArguments parsed, MftIndexSource source,
        RootKey? root, CancellationToken cancellationToken)
    {
        await using var index = await OpenIndexAsync(source, root, cancellationToken).ConfigureAwait(false);
        switch (parsed.Verb)
        {
            case DirectVerb.Content:
                await ReadContentAsync(index, parsed, cancellationToken).ConfigureAwait(false);
                return 0;
            default:
                WriteVerb(index, parsed, cancellationToken);
                return 0;
        }
    }

    internal void WriteVerb(FileIndex index, DirectArguments parsed, CancellationToken cancellationToken)
    {
        switch (parsed.Verb)
        {
            case DirectVerb.Scan:
                WriteStatus(index.Status);
                WriteInventory(index, cancellationToken);
                break;
            case DirectVerb.Search:
                Search(index, parsed, cancellationToken);
                break;
            case DirectVerb.Tree:
                var start = parsed.Path is null ? index.RootEntry(cancellationToken) : Resolve(index, parsed.Path, cancellationToken);
                _output.WriteLine(start.Path);
                WriteTree(start.RecordKey.RecordNumber, ChildLookup(index.Enumerate(new SearchQuery(null), cancellationToken)), 1, parsed.Depth);
                break;
            case DirectVerb.Children:
                var parent = parsed.Path is null ? index.RootEntry(cancellationToken) : Resolve(index, parsed.Path, cancellationToken);
                WriteRows(parent.Children(cancellationToken).OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase), parsed);
                break;
            case DirectVerb.Open:
                OpenFile(Resolve(index, parsed.Path, cancellationToken));
                break;
            case DirectVerb.Largest:
                var under = ResolveOptional(index, parsed.Under, cancellationToken);
                WriteRows(LargestFiles.Find(index, parsed.Count, under, cancellationToken), parsed);
                break;
            case DirectVerb.DuplicateNames:
                foreach (var group in DuplicateNameSieve.Find(index, cancellationToken).Take(parsed.Count))
                {
                    var groupFiles = group.Entries.Select(entry => entry.RecordKey).Distinct().Count();
                    _output.WriteLine($"{group.Name}: {group.Entries.Count} entries ({groupFiles} files), first {group.Entries[0].Path}");
                }

                break;
        }
    }

    // One mixed-row pass explains what the scan retained without materializing names or entry lists.
    void WriteInventory(FileIndex index, CancellationToken cancellationToken)
    {
        long files = 0, fileNames = 0, directories = 0, deleted = 0;
        long unknownSize = 0, unknownLastWrite = 0, hidden = 0;
        var newest = DateTime.MinValue;
        var linkedFiles = new HashSet<IndexRecordKey>();
        foreach (var row in index.EnumerateRows(new SearchQuery(null) { IncludeDeleted = true }, cancellationToken))
        {
            if (row.IsDeleted)
            {
                deleted++;
            }
            else if (row.IsDirectory)
            {
                directories++;
            }
            else
            {
                fileNames++;
                if (row.HasOtherLinks && !linkedFiles.Add(row.RecordKey))
                {
                    continue;
                }

                files++;
                unknownSize += row.IsSizeKnown ? 0 : 1;
                unknownLastWrite += row.IsLastWriteTimeKnown ? 0 : 1;
                hidden += (row.Attributes & FileAttributes.Hidden) != 0 ? 1 : 0;
                newest = row.IsLastWriteTimeKnown && row.LastWriteTime > newest ? row.LastWriteTime : newest;
            }
        }

        var root = index.Status.Root;
        cancellationToken.ThrowIfCancellationRequested();
        _output.WriteLine($"{root}: {files} live files ({fileNames} file names), {directories} live directories, {deleted} retained deleted rows");
        _output.WriteLine($"{root}: {unknownSize} files with unknown size, {unknownLastWrite} with unknown last-write time, {hidden} hidden, newest known last write {newest:u}");
    }

    /// <summary>The query a search runs: every flag lands on the matching <see cref="SearchQuery" /> member.</summary>
    internal static SearchQuery BuildQuery(DirectArguments parsed, FileEntry? under)
    {
        var mode = parsed.Exact ? NameMatchMode.Exact
            : parsed.Name?.IndexOfAny(['*', '?']) >= 0 ? NameMatchMode.Glob : NameMatchMode.Substring;
        return new SearchQuery(parsed.Name, mode)
        {
            CaseSensitive = parsed.CaseSensitive,
            Subtree = under,
            IsDirectory = parsed.Directories,
            SizeMinimum = parsed.MinimumSize,
            SizeMaximum = parsed.MaximumSize,
            LastWriteTimeMinimum = parsed.After,
            LastWriteTimeMaximum = parsed.Before,
            IncludeDeleted = parsed.IncludeFreed
        };
    }

    void Search(FileIndex index, DirectArguments parsed, CancellationToken cancellationToken)
    {
        var under = ResolveOptional(index, parsed.Under, cancellationToken);
        var query = BuildQuery(parsed, under);
        // The streaming form holds a snapshot borrow until it is disposed; Take stops it as soon as the limit is met.
        var matches = parsed.Stream ? index.Enumerate(query, cancellationToken) : index.Search(query, cancellationToken);
        WriteRows(matches.Take(parsed.Limit), parsed);
    }

    static FileEntry? ResolveOptional(FileIndex index, string? path, CancellationToken cancellationToken)
    {
        return path is null ? null : Resolve(index, path, cancellationToken);
    }

    static FileEntry Resolve(FileIndex index, string? path, CancellationToken cancellationToken)
    {
        return index.Find(path ?? string.Empty, cancellationToken) ?? throw new FileNotFoundException($"No entry at {path}.");
    }

    void WriteRows(IEnumerable<FileEntry> entries, DirectArguments parsed)
    {
        var count = 0;
        foreach (var entry in entries)
        {
            _output.WriteLine(DescribeRow(entry, parsed.IncludeFreed));
            count++;
        }

        _output.WriteLine($"{count} entries");
    }

    // Every link of a hard-linked file is a row of its own, so the line says when the same bytes are listed under
    // other paths too.
    internal static string DescribeRow(FileEntry entry, bool includeFreed)
    {
        var size = entry.IsDirectory ? "<dir>"
            : entry.IsSizeKnown ? entry.Size.ToString(CultureInfo.InvariantCulture)
            : entry.LastObservedSize is { } estimate ? $"{estimate.ToString(CultureInfo.InvariantCulture)} (estimate)"
            : "?";
        var line = entry.HasOtherLinks ? $"{entry.Path}  {size}  hard-linked" : $"{entry.Path}  {size}";
        return includeFreed ? $"{line}  deleted={entry.IsDeleted}" : line;
    }

    /// <summary>Groups every row under its parent's record number in one pass, so a tree never rescans the drive per directory.</summary>
    internal static Dictionary<ulong, List<FileEntry>> ChildLookup(IEnumerable<FileEntry> rows)
    {
        var lookup = new Dictionary<ulong, List<FileEntry>>();
        foreach (var row in rows)
        {
            if (row.Parent is not { } parent || parent.RecordKey.RecordNumber == row.RecordKey.RecordNumber)
            {
                continue;
            }

            if (!lookup.TryGetValue(parent.RecordKey.RecordNumber, out var siblings))
            {
                lookup[parent.RecordKey.RecordNumber] = siblings = [];
            }

            siblings.Add(row);
        }

        return lookup;
    }

    void WriteTree(ulong directory, Dictionary<ulong, List<FileEntry>> lookup, int level, int depth)
    {
        if (level > depth || !lookup.TryGetValue(directory, out var children))
        {
            return;
        }

        foreach (var child in children.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
        {
            _output.WriteLine($"{new string(' ', level * 2)}{child.Name}{(child.IsDirectory ? "/" : string.Empty)}");
            if (child.IsDirectory)
            {
                WriteTree(child.RecordKey.RecordNumber, lookup, level + 1, depth);
            }
        }
    }

    // Describes the entry, then opens it: a live entry opens through the volume, a dump entry cannot be opened and the library says so.
    // The first bytes are shown only on the console; output.log, an elevated run's ordinary file, gets the length alone.
    void OpenFile(FileEntry entry)
    {
        var key = entry.RecordKey;
        var lastWriteTime = entry.IsLastWriteTimeKnown
            ? entry.LastWriteTime.ToString("u", CultureInfo.InvariantCulture)
            : "<unknown>";
        _output.WriteLine($"{entry.ToString()}: record {key.RecordNumber}, sequence {key.SequenceNumber} on {key.Root} ({key.ProducerKind}), {entry.Attributes}, modified {lastWriteTime}, parent {entry.Parent?.Path}, valid {entry.IsValid}, disposed {entry.IsDisposed}");
        FileStream opened;
        try
        {
            opened = entry.OpenStream(FileAccess.Read);
        }
        catch (EntryIsDirectoryException)
        {
            // A directory has no bytes to stream; its handle still answers metadata queries.
            using var handle = entry.Open(FileAccess.Read);
            _output.WriteLine($"a directory: handle reports {File.GetAttributes(handle)}, written {File.GetLastWriteTimeUtc(handle):u}; use the children verb to list it");
            return;
        }

        using var stream = opened;
        if (_outputRedirectedToFile)
        {
            _output.WriteLine($"{stream.Length} bytes");
            return;
        }

        var buffer = new byte[16];
        var read = stream.Read(buffer, 0, buffer.Length);
        _output.WriteLine($"{stream.Length} bytes, first {read}: {Convert.ToHexString(buffer, 0, read)}");
    }
}
