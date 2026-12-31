using System.IO.Enumeration;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

/// <summary>
///     Blocks in unnamed shared-memory sections (<see cref="MemoryMappedFile.CreateNew(string, long)" /> with no name:
///     pagefile-backed on Windows, <c>memfd_create</c> on Linux), for tests that must not write block files. Names
///     behave as files do for everything the index relies on: a name holds one reference to its section, as a
///     directory entry holds a file, and every mapping holds another, so deleting or replacing a mapped name leaves
///     the mapping readable. A rename refuses an existing destination. An owner lock is a name that persists after
///     release and is never removed, and two indexes over one store contend for it exactly as two processes contend
///     for a lock file. Nothing is ever flushed. Names compare ordinally, exactly as given.
/// </summary>
sealed class MemoryBlockStore(TimeProvider clock) : BlockStore, IDisposable
{
    readonly Lock _gate = new();
    readonly HashSet<string> _directories = new(StringComparer.Ordinal);
    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    internal override bool PersistsBlocks => false;

    internal override void PrepareDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        lock (_gate)
        {
            _directories.Add(Path.TrimEndingDirectorySeparator(directory));
        }
    }

    internal override bool DirectoryExists(string directory)
    {
        lock (_gate)
        {
            return _directories.Contains(Path.TrimEndingDirectorySeparator(directory));
        }
    }

    internal override bool Exists(string path)
    {
        lock (_gate)
        {
            return _entries.ContainsKey(path);
        }
    }

    internal override void RequireExists(string path)
    {
        if (!Exists(path))
        {
            throw new FileNotFoundException($"No block is stored at '{path}'.", path);
        }
    }

    internal override long? TryGetLength(string path)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(path, out var entry) ? entry.Section?.Length ?? 0 : null;
        }
    }

    internal SafeMemoryMappedFileHandle? TryGetSectionHandle(string path)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(path, out var entry) ? entry.Section?.File.SafeMemoryMappedFileHandle : null;
        }
    }

    internal override BlockMappingParts CreateMapping(string path, long length, bool deleteOnClose)
    {
        var section = new Section(MemoryMappedFile.CreateNew(null, length), length);
        MemoryMappedViewAccessor? view = null;
        try
        {
            // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the returned mapping parts; the catch disposes it on every other exit
            view = section.File.CreateViewAccessor(0, length, MemoryMappedFileAccess.ReadWrite);
            if (!deleteOnClose)
            {
                lock (_gate)
                {
                    RequireDirectoryOf(path);
                    if (_entries.TryGetValue(path, out var replaced))
                    {
                        RefuseHeldLock(path, replaced);
                        RemoveLocked(path, replaced);
                    }

                    section.References++;
                    _entries.Add(path, new Entry(section, clock.GetUtcNow().UtcDateTime));
                }
            }

            return new BlockMappingParts(new Lease(this, section), view);
        }
        catch
        {
            view?.Dispose();
            section.File.Dispose();
            throw;
        }
    }

    internal override BlockMappingParts OpenMapping(string path, long length)
    {
        var section = AddReference(path);
        try
        {
            return new BlockMappingParts(new Lease(this, section),
                section.File.CreateViewAccessor(0, length, MemoryMappedFileAccess.ReadWrite));
        }
        catch
        {
            Release(section);
            throw;
        }
    }

    internal override BlockMappingParts ExtendMapping(BlockMappingParts current, string path, long length)
    {
        var source = ((Lease)current.Owner).Section;
        bool deleteOnClose;
        lock (_gate)
        {
            deleteOnClose = !_entries.TryGetValue(path, out var entry) || !ReferenceEquals(entry.Section, source);
        }

        var replacement = CreateMapping(path, length, deleteOnClose);
        try
        {
            Copy(source.File, replacement.View, source.Length);
            return replacement;
        }
        catch
        {
            replacement.View.Dispose();
            replacement.Owner.Dispose();
            if (!deleteOnClose)
            {
                Delete(path);
            }

            throw;
        }
    }

    static void Copy(MemoryMappedFile source, MemoryMappedViewAccessor target, long length)
    {
        using var input = source.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
        var buffer = new byte[1024 * 1024];
        for (long offset = 0; offset < length; offset += buffer.Length)
        {
            var count = (int)Math.Min(buffer.Length, length - offset);
            input.ReadArray(offset, buffer, 0, count);
            target.WriteArray(offset, buffer, 0, count);
        }
    }

    internal override void Move(string source, string destination)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(source, out var entry))
            {
                throw new FileNotFoundException($"No block is stored at '{source}'.", source);
            }

            RefuseHeldLock(source, entry);
            if (_entries.ContainsKey(destination))
            {
                throw new IOException($"Cannot move '{source}': '{destination}' already exists.");
            }

            RequireDirectoryOf(destination);
            _entries.Remove(source);
            _entries.Add(destination, entry);
        }
    }

    internal override void Delete(string path)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(path, out var entry))
            {
                RefuseHeldLock(path, entry);
                RemoveLocked(path, entry);
            }
        }
    }

    internal override IEnumerable<BlockStoreEntry> EnumerateEntries(string directory, string pattern)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(directory);
        lock (_gate)
        {
            if (!_directories.Contains(trimmed))
            {
                throw new DirectoryNotFoundException($"No directory '{directory}' is prepared in this store.");
            }

            return _entries
                .Where(pair => string.Equals(Path.GetDirectoryName(pair.Key), trimmed, StringComparison.Ordinal) &&
                               FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(pair.Key),
                                   ignoreCase: false))
                .Select(pair => new BlockStoreEntry(pair.Key, pair.Value.Section?.Length ?? 0,
                    pair.Value.LastWriteTimeUtc))
                .ToList();
        }
    }

    internal override IDisposable? TryAcquireOwner(string canonicalBlockPath)
    {
        var lockPath = BlockOwnerLock.LockPathFor(canonicalBlockPath);
        lock (_gate)
        {
            if (!_directories.Contains(Path.GetDirectoryName(lockPath) ?? string.Empty))
            {
                return null;
            }

            if (_entries.TryGetValue(lockPath, out var existing))
            {
                if (existing.Section is not null || existing.IsHeld)
                {
                    return null;
                }

                existing.IsHeld = true;
                return new OwnerLock(this, existing);
            }

            var created = new Entry(null, clock.GetUtcNow().UtcDateTime) { IsHeld = true };
            _entries.Add(lockPath, created);
            return new OwnerLock(this, created);
        }
    }

    internal override bool TryReadStart(string path, Span<byte> page)
    {
        var section = AddReference(path);
        try
        {
            var count = (int)Math.Min(page.Length, section.Length);
            var buffer = new byte[count];
            using (var view = section.File.CreateViewAccessor(0, count, MemoryMappedFileAccess.Read))
            {
                view.ReadArray(0, buffer, 0, count);
            }

            buffer.CopyTo(page);
            return count == page.Length;
        }
        finally
        {
            Release(section);
        }
    }

    /// <summary>Drops every name. Blocks still mapped keep their sections until they are disposed.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var (path, entry) in _entries.ToList())
            {
                RemoveLocked(path, entry);
            }

            _directories.Clear();
        }
    }

    /// <summary>Takes a mapping's reference on the section stored at <paramref name="path" />.</summary>
    Section AddReference(string path)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(path, out var entry) || entry.Section is not { } section)
            {
                throw new FileNotFoundException($"No block is stored at '{path}'.", path);
            }

            section.References++;
            return section;
        }
    }

    void Release(Section section)
    {
        lock (_gate)
        {
            ReleaseLocked(section);
        }
    }

    void RemoveLocked(string path, Entry entry)
    {
        _entries.Remove(path);
        if (entry.Section is { } section)
        {
            ReleaseLocked(section);
        }
    }

    static void ReleaseLocked(Section section)
    {
        section.References--;
        if (section.References == 0)
        {
            section.File.Dispose();
        }
    }

    void RequireDirectoryOf(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is null || !_directories.Contains(directory))
        {
            throw new DirectoryNotFoundException($"No directory is prepared in this store for '{path}'.");
        }
    }

    static void RefuseHeldLock(string path, Entry entry)
    {
        if (entry.IsHeld)
        {
            throw new IOException($"'{path}' is an owner lock that is held.");
        }
    }

    /// <summary>One shared-memory section and how many names and mappings still hold it.</summary>
    sealed class Section(MemoryMappedFile file, long length)
    {
        internal MemoryMappedFile File { get; } = file;
        internal long Length { get; } = length;
        internal int References { get; set; } = 1;
    }

    /// <summary>A stored name: a block's section, or no section for an owner lock.</summary>
    sealed class Entry(Section? section, DateTime lastWriteTimeUtc)
    {
        internal Section? Section { get; } = section;
        internal DateTime LastWriteTimeUtc { get; } = lastWriteTimeUtc;
        internal bool IsHeld { get; set; }
    }

    /// <summary>A mapping's reference on its section, released once when the block is disposed.</summary>
    sealed class Lease(MemoryBlockStore store, Section section) : IDisposable
    {
        internal Section Section => section;
        int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                store.Release(section);
            }
        }
    }

    /// <summary>A held owner lock; its name stays in the store after release.</summary>
    sealed class OwnerLock(MemoryBlockStore store, Entry entry) : IDisposable
    {
        int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            lock (store._gate)
            {
                entry.IsHeld = false;
            }
        }
    }
}
