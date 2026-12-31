namespace MFTLib.Index;

/// <summary>
///     One search over the current snapshot. Every filter that is null is not applied.
///     <see cref="MatchMode" /> says how <see cref="NamePattern" /> is compared with a name.
/// </summary>
public sealed record SearchQuery
{
    /// <summary>Creates a query for the supplied name pattern and match mode.</summary>
    /// <param name="namePattern">The <see cref="NamePattern" />, or null to skip name filtering.</param>
    /// <param name="matchMode">The <see cref="MatchMode" />. Defaults to substring matching.</param>
    public SearchQuery(string? namePattern, NameMatchMode matchMode = NameMatchMode.Substring)
    {
        NamePattern = namePattern;
        MatchMode = matchMode;
    }

    /// <summary>
    ///     The text to match. Null disables name filtering. An empty pattern matches only an
    ///     empty name in exact or glob mode, and every name in substring mode.
    /// </summary>
    public string? NamePattern { get; init; }

    /// <summary>
    ///     Exact compares the whole name, substring looks inside it and glob matches the whole name against
    ///     <c>*</c> and <c>?</c>. An undefined value makes the search throw <see cref="ArgumentOutOfRangeException" />.
    /// </summary>
    public NameMatchMode MatchMode { get; init; }

    /// <summary>By default, names are folded with invariant upper-casing, as NTFS does for ASCII.</summary>
    public bool CaseSensitive { get; init; }

    /// <summary>
    ///     Restricts results to the subtree rooted at this entry, including the entry itself. Null applies no restriction.
    ///     The query validates the handle against its borrowed snapshot. A default <see cref="FileEntry" />,
    ///     a handle from another index or a replaced block, and a handle superseded by row-slot reuse are rejected.
    ///     Take a new anchor after rescanning its root; rescanning a different root leaves the anchor valid.
    /// </summary>
    public FileEntry? Subtree { get; init; }

    /// <summary>True returns only directories, false returns only files, null applies no filter.</summary>
    public bool? IsDirectory { get; init; }

    /// <summary>Inclusive lower size bound in bytes. Excludes rows whose size is unknown.</summary>
    public long? SizeMinimum { get; init; }

    /// <summary>Inclusive upper size bound in bytes. Excludes rows whose size is unknown.</summary>
    public long? SizeMaximum { get; init; }

    /// <summary>
    ///     Inclusive lower bound on <see cref="FileEntry.LastWriteTime" />. Supply a UTC <see cref="DateTime" />;
    ///     raw ticks are compared without <see cref="DateTime.Kind" /> conversion. Excludes unknown timestamps.
    /// </summary>
    public DateTime? LastWriteTimeMinimum { get; init; }

    /// <summary>
    ///     Inclusive upper bound on <see cref="FileEntry.LastWriteTime" />. Supply a UTC <see cref="DateTime" />;
    ///     raw ticks are compared without <see cref="DateTime.Kind" /> conversion. Excludes unknown timestamps.
    /// </summary>
    public DateTime? LastWriteTimeMaximum { get; init; }

    /// <summary>
    ///     True also returns deleted rows: those the journal deleted and those a scan imported as freed records.
    ///     Every other filter still applies. The default returns live rows only.
    /// </summary>
    public bool IncludeDeleted { get; init; }

    /// <summary>
    ///     True returns one row for each file among the rows the other filters match, so a file with several hard links
    ///     counts once: its record row when that matches, otherwise one of its matching links. A file is one
    ///     <see cref="IndexRecordKey" />, so it is counted once per root. The default returns one row per link.
    ///     A walk root has a separate key for every path, so this changes nothing there.
    ///     It cannot be combined with <see cref="IncludeDeleted" />: the query throws <see cref="ArgumentException" />.
    /// </summary>
    public bool OneRowPerFile { get; init; }
}
