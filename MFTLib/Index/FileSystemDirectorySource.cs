using System.IO.Enumeration;

namespace MFTLib.Index;

/// <summary>The production <see cref="IDirectorySource" />: the real file system through <see cref="FileSystemEnumerator{TResult}" />.</summary>
sealed class FileSystemDirectorySource : IDirectorySource
{
    public static readonly FileSystemDirectorySource Instance = new();

    static readonly EnumerationOptions Options = EnumerationProducer.CreateDirectoryEnumerationOptions();

    FileSystemDirectorySource()
    {
    }

    public void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer
    {
        using var enumerator = new Enumerator<TConsumer>(path, consumer);
        do
        {
            enumerator.BeforeAdvance();
        }
        while (enumerator.MoveNext());
    }

    public bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime lastWriteTimeUtc)
    {
        // A missing directory reads as the 1601 epoch with no exception, which is not an observation.
        var information = new DirectoryInfo(path);
        if (!information.Exists)
        {
            attributes = default;
            lastWriteTimeUtc = default;
            return false;
        }

        attributes = information.Attributes;
        lastWriteTimeUtc = information.LastWriteTimeUtc;
        return true;
    }

    sealed class Enumerator<TConsumer>(string path, TConsumer consumer)
        : FileSystemEnumerator<bool>(path, Options)
        where TConsumer : struct, IDirectoryEntryConsumer
    {
        TConsumer _consumer = consumer;

        public void BeforeAdvance() => _consumer.BeforeAdvance();

        protected override bool TransformEntry(ref FileSystemEntry entry)
        {
            _consumer.Accept(new DirectoryEntry(entry.FileName, entry.IsDirectory, entry.Attributes,
                entry.Length, entry.LastWriteTimeUtc));
            return true;
        }
    }
}
