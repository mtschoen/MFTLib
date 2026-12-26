namespace MFTLib.Index;

readonly record struct WalkDirectoryWork(string Path, uint RowIndex);

readonly record struct WalkBufferedEntry(
    int NameOffset, int NameLength, RowColumns Columns, bool CanDescend);

// The result owns its List and ArrayBufferWriter; neither escapes before Read returns.
sealed class WalkDirectoryBuffer(WalkDirectoryWork directory)
{
    internal WalkDirectoryWork Directory { get; } = directory;
    internal List<WalkBufferedEntry> Entries { get; } = [];
    internal System.Buffers.ArrayBufferWriter<char> Names { get; } = new();
    internal bool SubtreeSkipped { get; set; }

    internal ReadOnlySpan<char> Name(in WalkBufferedEntry entry) =>
        Names.WrittenSpan.Slice(entry.NameOffset, entry.NameLength);
}
