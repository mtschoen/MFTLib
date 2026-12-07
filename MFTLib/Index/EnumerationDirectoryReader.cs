using System.Text.RegularExpressions;

namespace MFTLib.Index;

sealed class EnumerationDirectoryReader
{
    readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _prunedNames;
    readonly Regex[] _prunedNamePatterns;
    readonly HashSet<string> _prunedPaths;
    readonly FileAttributes _prunedAttributes;
    readonly bool _pruneDotDirectories;
    readonly IDirectorySource _source;

    public EnumerationDirectoryReader(EnumerationProducerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var walk = options.DirectoryWalk;
        _prunedNames = new HashSet<string>(walk.PrunedDirectoryNames, DirectoryWalkOptions.PathComparer)
            .GetAlternateLookup<ReadOnlySpan<char>>();

        _prunedNamePatterns = [.. walk.PrunedDirectoryNamePatterns];
        _prunedPaths = new HashSet<string>(walk.PathsWithin(options.Root, options.RootDirectory), DirectoryWalkOptions.PathComparer);
        _prunedAttributes = walk.PrunedDirectoryAttributes;
        _pruneDotDirectories = walk.PruneDotDirectories;
        _source = options.DirectorySource;
    }

    internal Action<string, int>? BeforeMoveNext { get; set; }

    public EnumerationDirectoryBuffer Read(EnumerationDirectoryWork directory, CancellationToken cancellationToken)
    {
        var result = new EnumerationDirectoryBuffer(directory);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _source.Read(directory.Path, new EntryBuffer(this, directory, result, cancellationToken));
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException
                                              or DirectoryNotFoundException or IOException)
        {
            result.SubtreeSkipped = true;
        }

        return result;
    }

    /// <summary>Copies each entry into the directory's buffer; a struct, so the source calls it without dispatch.</summary>
    struct EntryBuffer(EnumerationDirectoryReader reader, EnumerationDirectoryWork directory,
        EnumerationDirectoryBuffer result, CancellationToken cancellationToken) : IDirectoryEntryConsumer
    {
        int _observed;

        public readonly void BeforeAdvance()
        {
            reader.BeforeMoveNext?.Invoke(directory.Path, _observed);
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void Accept(in DirectoryEntry entry)
        {
            _observed++;
            reader.Buffer(in entry, directory, result);
        }
    }

    void Buffer(in DirectoryEntry entry, EnumerationDirectoryWork directory, EnumerationDirectoryBuffer result)
    {
        var isDirectory = entry.IsDirectory;
        var isReparsePoint = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        var canDescend = false;
        if (isDirectory && !isReparsePoint && !IsPrunedByName(in entry))
        {
            if (_prunedPaths.Count == 0)
            {
                canDescend = true;
            }
            else
            {
                var fullPath = Path.Join(directory.Path, entry.Name);
                canDescend = !_prunedPaths.Contains(DirectoryWalkOptions.NormalizePath(fullPath));
            }
        }

        var offset = result.Names.WrittenCount;
        entry.Name.CopyTo(result.Names.GetSpan(entry.Name.Length));
        result.Names.Advance(entry.Name.Length);

        var columns = new RowColumns(directory.RowIndex,
            RowFlags.InUse | (isDirectory ? RowFlags.Directory : RowFlags.None),
            (uint)entry.Attributes, isDirectory ? 0 : entry.Length,
            entry.LastWriteTimeUtc.UtcDateTime.Ticks, SequenceNumber: 0);

        result.Entries.Add(new EnumerationBufferedEntry(offset, entry.Name.Length, columns, canDescend));
    }

    bool IsPrunedByName(in DirectoryEntry entry) =>
        (entry.Attributes & _prunedAttributes) != 0 ||
        (_pruneDotDirectories && entry.Name is ['.', ..]) ||
        _prunedNames.Contains(entry.Name) ||
        MatchesPrunedPattern(entry.Name);

    bool MatchesPrunedPattern(ReadOnlySpan<char> fileName)
    {
        foreach (var pattern in _prunedNamePatterns)
        {
            if (pattern.IsMatch(fileName))
            {
                return true;
            }
        }

        return false;
    }
}
