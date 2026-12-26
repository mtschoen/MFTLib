namespace MFTLib.Index;

/// <summary>
///     One entry of a directory as the walk needs it. The name span is valid only during the
///     <see cref="IDirectoryEntryConsumer.Accept" /> call that receives it. A null <see cref="LastWriteTimeUtc" />
///     means the source could not represent the entry's last-write time (for example, an out-of-range FILETIME),
///     so the reader records the row with <see cref="RowFlags.LastWriteTimeUnknown" /> and zero ticks.
/// </summary>
readonly ref struct DirectoryEntry(ReadOnlySpan<char> name, bool isDirectory, FileAttributes attributes,
    long length, DateTimeOffset? lastWriteTimeUtc)
{
    public ReadOnlySpan<char> Name { get; } = name;
    public bool IsDirectory { get; } = isDirectory;
    public FileAttributes Attributes { get; } = attributes;
    public long Length { get; } = length;

    /// <summary>
    ///     The entry's last-write time in UTC, or null when the source could not represent it so the reader records
    ///     the row with <see cref="RowFlags.LastWriteTimeUnknown" /> and zero ticks.
    /// </summary>
    public DateTimeOffset? LastWriteTimeUtc { get; } = lastWriteTimeUtc;
}

/// <summary>
///     Receives one directory's entries. A source takes it as a struct type argument, so the per-entry calls
///     are direct and only the per-directory <see cref="IDirectorySource.Read{TConsumer}" /> call is an interface call.
/// </summary>
interface IDirectoryEntryConsumer
{
    /// <summary>Called before every attempt to advance to the next entry, and once more before the final attempt that finds none.</summary>
    void BeforeAdvance();

    void Accept(in DirectoryEntry entry);
}

/// <summary>
///     Where the directory walk reads directories from. Production reads the file system; tests may serve a
///     tree held in memory. The walk's pruning, scheduling and buffering stay with the caller. A path is taken as the
///     file system spells it: a name ending in a space or a period names that entry, not the one Windows
///     normalization would rewrite it to.
/// </summary>
interface IDirectorySource
{
    /// <summary>
    ///     Offers every entry of <paramref name="path" /> to <paramref name="consumer" />, with no recursion and with
    ///     hidden and system entries included. Faults surface as the file system's own exceptions: an unreadable
    ///     directory throws <see cref="UnauthorizedAccessException" />, a missing one
    ///     <see cref="DirectoryNotFoundException" />.
    /// </summary>
    void Read<TConsumer>(string path, TConsumer consumer) where TConsumer : struct, IDirectoryEntryConsumer;

    /// <summary>
    ///     The attributes and last-write time of the directory itself, or false when it does not exist.
    ///     <paramref name="lastWriteTimeUtc" /> is null when the directory exists but its last-write time cannot be
    ///     represented (for example, an out-of-range FILETIME). Unreadable directories throw the file system's own
    ///     exceptions.
    /// </summary>
    bool TryReadDirectory(string path, out FileAttributes attributes, out DateTime? lastWriteTimeUtc);
}
