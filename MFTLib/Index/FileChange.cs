namespace MFTLib.Index;

/// <summary>
///     One applied journal change. <see cref="Entry" /> is a live handle whose values are
///     current, not frozen, so its own <c>Path</c> reflects every later entry in the same batch.
///     It is bound to the file incarnation the change happened to: when a later record in the
///     same batch or a later batch creates a different file in the deleted file's row slot, the
///     handle reads <see cref="FileEntry.IsDeleted" /> and refuses its row columns, so read
///     <see cref="Path" />, <see cref="PreviousPath" /> and <see cref="Timestamp" /> for the facts of the event.
///     <see cref="Path" /> is the full path this change happened at, captured at the mutation, and
///     <see cref="PreviousPath" /> is the full path a rename or move came from. Each is null when the row's
///     ancestry could not be walked up to the root (a detached row, a broken or cyclic parent link, or a chain deeper
///     than the supported depth), so a string that is present is always a location; <see cref="Name" /> is
///     the row's own name, captured at the same moment, and is always present.
///     <see cref="Timestamp" /> is the UTC timestamp of the USN journal record that
///     produced this change, captured at the mutation like <see cref="Path" />: it does
///     not move when a later record in the same batch (including a coalesced close record)
///     touches the row, and a delete's timestamp survives the tombstone, so it is the event time of
///     the change. It is never the file's last-write time: a journal record carries no such
///     observation, so the entry reports <see cref="FileEntry.LastWriteTime" /> as scanned or marks
///     <see cref="FileEntry.IsLastWriteTimeKnown" /> false.
/// </summary>
public sealed record FileChange
{
    /// <summary>Creates one applied change.</summary>
    /// <param name="kind">What happened to the entry.</param>
    /// <param name="entry">A live handle to the changed entry.</param>
    /// <param name="site">The full path and name this change happened at.</param>
    /// <param name="timestamp">The UTC timestamp of the journal record that produced this change.</param>
    /// <param name="previousPath">The full path a rename or move came from; otherwise null.</param>
    internal FileChange(FileChangeKind kind, FileEntry entry, ChangeSite site, DateTime timestamp,
        string? previousPath = null)
    {
        ArgumentNullException.ThrowIfNull(site.Name);
        Kind = kind;
        Entry = entry;
        Path = site.Path;
        Name = site.Name;
        Timestamp = timestamp;
        PreviousPath = previousPath;
    }

    /// <summary>What happened to the entry.</summary>
    public FileChangeKind Kind { get; init; }

    /// <summary>
    ///     A live handle to the changed entry; its values are current, not frozen. After the entry is deleted
    ///     and a newer file or link reuses its row slot, the handle is superseded: <see cref="FileEntry.IsDeleted" /> is
    ///     true and its row columns throw, while <see cref="FileEntry.RecordKey" />, <see cref="FileEntry.Root" />,
    ///     <see cref="Path" />, <see cref="PreviousPath" /> and <see cref="Timestamp" /> still describe the event.
    /// </summary>
    public FileEntry Entry { get; init; }

    /// <summary>
    ///     The full path this change happened at, captured at the mutation; null when the ancestry could not be
    ///     walked up to the root, in which case <see cref="Name" /> is all there is to show.
    /// </summary>
    public string? Path { get; init; }

    /// <summary>The name of the changed file at the mutation, never a path and never null.</summary>
    public string Name { get; init; }

    /// <summary>When the change happened, from the journal record rather than the clock at delivery; always UTC.</summary>
    public DateTime Timestamp { get; init; }

    /// <summary>
    ///     The full path a rename or move came from. Null for every other <see cref="Kind" />, and for a
    ///     <see cref="FileChangeKind.Renamed" /> change whose previous ancestry could not be walked up to the root.
    /// </summary>
    public string? PreviousPath { get; init; }
}
