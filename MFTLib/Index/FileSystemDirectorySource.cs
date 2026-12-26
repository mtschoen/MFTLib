using System.IO.Enumeration;

namespace MFTLib.Index;

/// <summary>The production <see cref="IDirectorySource" />: the real file system through <see cref="FileSystemEnumerator{TResult}" />.</summary>
sealed class FileSystemDirectorySource : IDirectorySource
{
    public static readonly FileSystemDirectorySource Instance = new();

    internal static readonly EntryReadHooks Hooks = new();

    internal sealed class EntryReadHooks
    {
        internal Action<string, ReadOnlySpan<char>>? _beforeEntryRead;

        internal void ResetToDefaults() => _beforeEntryRead = null;
    }

    static readonly EnumerationOptions Options = CreateDirectoryEnumerationOptions();

    FileSystemDirectorySource()
    {
    }

    internal static EnumerationOptions CreateDirectoryEnumerationOptions() => new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        // An MFT scan includes hidden and system entries, so the walk must include them too.
        AttributesToSkip = 0,
        // Zero keeps the framework default. A 64 KB buffer cost about 10% wall time and 15% CPU
        // on a local NTFS tree of mostly small directories.
        BufferSize = 0
    };

    public void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer
    {
        using var enumerator = new Enumerator<TConsumer>(path, consumer);
        do
        {
            enumerator.BeforeAdvance();
        }
        while (enumerator.MoveNext());
    }

    public bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime? lastWriteTimeUtc)
    {
        // A missing directory reads as the 1601 epoch with no exception, which is not an observation.
        var information = new DirectoryInfo(PlatformFinalPath.ToHostPath(path));
        if (!information.Exists)
        {
            attributes = default;
            lastWriteTimeUtc = null;
            return false;
        }

        attributes = information.Attributes;
        lastWriteTimeUtc = TryReadLastWriteTimeUtc(information);
        return true;
    }

    static DateTime? TryReadLastWriteTimeUtc(DirectoryInfo information)
    {
        try
        {
            return information.LastWriteTimeUtc;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    sealed class Enumerator<TConsumer> : FileSystemEnumerator<bool>
        where TConsumer : struct, IDirectoryEntryConsumer
    {
        readonly string _path;
        TConsumer _consumer;

        // Opened in the host form, so "dir " is not read as its sibling "dir"; entry failures name the path as given.
        public Enumerator(string path, TConsumer consumer) : base(PlatformFinalPath.ToHostPath(path), Options)
        {
            _path = path;
            _consumer = consumer;
        }

        public void BeforeAdvance() => _consumer.BeforeAdvance();

        protected override bool TransformEntry(ref FileSystemEntry entry)
        {
            var name = entry.FileName;
            bool isDirectory;
            FileAttributes attributes;
            long length;
            DateTimeOffset? lastWriteTimeUtc;
            try
            {
                Hooks._beforeEntryRead?.Invoke(_path, name);
                isDirectory = entry.IsDirectory;
                attributes = entry.Attributes;
                length = entry.Length;
                lastWriteTimeUtc = TryReadLastWriteTimeUtc(ref entry);
            }
            catch (Exception exception) when (WalkDirectoryReader.ShouldWrapEntryFailure(exception))
            {
                throw WalkDirectoryReader.WrapEntryFailure(_path, name, exception);
            }

            _consumer.Accept(new DirectoryEntry(name, isDirectory, attributes, length, lastWriteTimeUtc));
            return true;
        }

        static DateTimeOffset? TryReadLastWriteTimeUtc(ref FileSystemEntry entry)
        {
            try
            {
                return entry.LastWriteTimeUtc;
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }
    }
}
