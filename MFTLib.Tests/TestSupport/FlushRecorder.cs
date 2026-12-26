using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Stands in for a disk with a volatile write cache under one block. A flush of a view range copies the range, as the
///     mapping holds it at that moment, into the cache; a flush of the file commits the cache. An entry of
///     <see cref="ImagesAfterEachFlush" /> is the worst a power loss right after that flush could leave in the file: the
///     committed ranges and the range just written, with every earlier uncommitted range lost and read as zeros.
/// </summary>
sealed class FlushRecorder
{
    readonly BlockFile _block;
    readonly byte[] _cache;
    byte[] _committed;

    FlushRecorder(BlockFile block)
    {
        _block = block;
        _cache = new byte[block.Length];
        _committed = new byte[block.Length];
    }

    /// <summary>Every flush in order; a flush of the file has no range.</summary>
    public List<Flush> Flushes { get; } = [];

    public List<byte[]> ImagesAfterEachFlush { get; } = [];

    /// <summary>Replaces the native flushes of <paramref name="block" />, a file the caller keeps mapped, on every platform.</summary>
    public static FlushRecorder Attach(BlockFile block)
    {
        var recorder = new FlushRecorder(block);
        block.Hooks._flushViewRange = recorder.RecordView;
        block.Hooks._synchronizeViewRange = (start, end, _) => recorder.RecordView(start, end);
        block.Hooks._flushFile = recorder.RecordFile;
        return recorder;
    }

    int RecordView(long start, long end)
    {
        using var file = new FileStream(_block.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Position = start;
        var range = _cache.AsSpan(checked((int)start)..checked((int)end));
        file.ReadExactly(range);
        Flushes.Add(new Flush(start, end, _block.Header.IsComplete));
        byte[] image = [.. _committed];
        range.CopyTo(image.AsSpan(checked((int)start)));
        ImagesAfterEachFlush.Add(image);
        return 0;
    }

    void RecordFile()
    {
        Flushes.Add(Flush.OfFile(_block.Header.IsComplete));
        _committed = [.. _cache];
        ImagesAfterEachFlush.Add(_committed);
    }

    /// <summary>One flush and whether the block was marked complete when it ran.</summary>
    public readonly record struct Flush(long Start, long End, bool FlagSet)
    {
        public static Flush OfFile(bool flagSet) => new(-1, -1, flagSet);

        /// <summary>The last flush of a completion: the header page, with the flag set.</summary>
        public static Flush OfCompleteHeader => new(0, BlockLayout.HeaderRegionBytes, true);
    }
}
