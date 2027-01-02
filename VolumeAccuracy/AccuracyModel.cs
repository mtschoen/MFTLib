namespace VolumeAccuracy;

// The inputs and outcome classes of the accuracy check, which compares MFTLib's rows of a volume with an independent
// directory walk of the same volume. Everything here is plain data so the comparison runs over synthetic inputs.

/// <summary>One entry the directory walk listed: the values come from the parent directory's listing.</summary>
internal sealed record WalkEntry(string Path, bool IsDirectory, long Size, FileAttributes Attributes, DateTime LastWriteTimeUtc)
{
    internal bool IsReparsePoint => (Attributes & FileAttributes.ReparsePoint) != 0;
}

/// <summary>A directory the walk could not list, with the failure that stopped it.</summary>
internal sealed record InaccessibleDirectory(string Path, string Reason);

/// <summary>Everything the directory walk saw: the listed entries and the directories it could not open.</summary>
internal sealed record WalkSnapshot(IReadOnlyList<WalkEntry> Entries, IReadOnlyList<InaccessibleDirectory> Inaccessible);

/// <summary>One live MFTLib row: its rendered path, kind, size when known, MFT record number and last write when known.</summary>
internal sealed record MftObservation(string Path, bool IsDirectory, long? Size, ulong RecordNumber, DateTime? LastWriteTimeUtc);

/// <summary>
///     A fresh look at one path, taken after both passes: what the file system says now. <paramref name="LatestChangeUtc" />
///     is the latest of the creation, last-write and change times, so a rename or create after the first pass shows.
/// </summary>
internal sealed record EntryProbeResult(bool IsDirectory, long Size, DateTime LastWriteTimeUtc, DateTime LatestChangeUtc)
{
    /// <summary>The path could not be queried: it is evidence of neither presence nor absence, and agrees with nothing.</summary>
    internal static EntryProbeResult Unreadable { get; } = new(false, -1, DateTime.MinValue, DateTime.MinValue);

    internal bool IsUnreadable => ReferenceEquals(this, Unreadable);
}

/// <summary>How the comparison runs.</summary>
/// <param name="RootPath">The volume root both passes start at.</param>
/// <param name="CaseInsensitive">Whether paths compare without regard to case (true on Windows).</param>
/// <param name="PassStartUtc">When the first pass started; anything changed at or after it is volatile.</param>
/// <param name="ExampleLimit">How many example paths each class keeps.</param>
/// <param name="CompareLastWrite">Whether a differing last-write time is a difference.</param>
internal sealed record AccuracyOptions(string RootPath, bool CaseInsensitive, DateTime PassStartUtc, int ExampleLimit, bool CompareLastWrite)
{
    internal StringComparison Comparison => CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal StringComparer Comparer => CaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}

/// <summary>Whether a class is the two passes agreeing, a difference with a known cause, or a difference nobody explained.</summary>
internal enum AccuracyStanding { Agreement, Explained, Unexplained }

/// <summary>
///     Every outcome and walk-coverage obstacle the comparison counts. Each compared path gets one comparison outcome;
///     inaccessible and reparse-point directories are also counted as obstacles, and extra occurrences of a path count as duplicates.
/// </summary>
internal enum AccuracyClass
{
    Matched,
    NtfsMetafile,
    ReparsePointNotDescended,
    UnderReparsePoint,
    InaccessibleDirectory,
    UnderInaccessibleDirectory,
    StaleDirectoryListing,
    Volatile,
    DeletedAfterScan,
    MovedAfterScan,
    SizeChanging,
    ReplacedDuringScan,
    WalkOnly,
    MftOnly,
    DetachedRow,
    SizeMismatch,
    KindMismatch,
    LastWriteMismatch,
    SizeUnknown,
    DuplicatePath
}

/// <summary>The printed name, standing and one-line meaning of each class.</summary>
internal static class AccuracyClasses
{
    internal static IReadOnlyList<AccuracyClass> All { get; } = Enum.GetValues<AccuracyClass>();

    internal static AccuracyStanding Standing(AccuracyClass outcome) => outcome switch
    {
        AccuracyClass.Matched => AccuracyStanding.Agreement,
        AccuracyClass.NtfsMetafile or AccuracyClass.ReparsePointNotDescended
            or AccuracyClass.UnderReparsePoint or AccuracyClass.InaccessibleDirectory or AccuracyClass.UnderInaccessibleDirectory
            or AccuracyClass.StaleDirectoryListing or AccuracyClass.Volatile
            or AccuracyClass.DeletedAfterScan or AccuracyClass.MovedAfterScan or AccuracyClass.SizeChanging
            or AccuracyClass.ReplacedDuringScan => AccuracyStanding.Explained,
        _ => AccuracyStanding.Unexplained
    };

    internal static string Name(AccuracyClass outcome) => outcome switch
    {
        AccuracyClass.Matched => "matched",
        AccuracyClass.NtfsMetafile => "ntfs-metafile",
        AccuracyClass.ReparsePointNotDescended => "reparse-point-not-descended",
        AccuracyClass.UnderReparsePoint => "under-reparse-point",
        AccuracyClass.InaccessibleDirectory => "inaccessible-directory",
        AccuracyClass.UnderInaccessibleDirectory => "under-inaccessible-directory",
        AccuracyClass.StaleDirectoryListing => "stale-directory-listing",
        AccuracyClass.Volatile => "volatile",
        AccuracyClass.DeletedAfterScan => "deleted-after-scan",
        AccuracyClass.MovedAfterScan => "moved-after-scan",
        AccuracyClass.SizeChanging => "size-changing",
        AccuracyClass.ReplacedDuringScan => "replaced-during-scan",
        AccuracyClass.WalkOnly => "walk-only",
        AccuracyClass.MftOnly => "mftlib-only",
        AccuracyClass.DetachedRow => "mftlib-detached-row",
        AccuracyClass.SizeMismatch => "size-mismatch",
        AccuracyClass.KindMismatch => "kind-mismatch",
        AccuracyClass.LastWriteMismatch => "last-write-mismatch",
        AccuracyClass.SizeUnknown => "mftlib-size-unknown",
        _ => "duplicate-path"
    };
}
