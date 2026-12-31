namespace MFTLib;

/// <summary>
///     Configures freed-record inclusion for a cold MFT scan, broker-backed or in-process. Scan progress
///     arrives through <see cref="MFTLib.Index.FileIndexOptions.ScanProgress" />.
/// </summary>
public sealed record MftScanOptions
{
    /// <summary>
    ///     When true, the scan also imports MFT records that NTFS has freed: each becomes a row
    ///     with <see cref="MFTLib.Index.FileEntry.IsDeleted" /> true that exists only for this scan, and a later
    ///     watch applies journal events to live rows only. A freed row whose parent chain still
    ///     verifies keeps its parent and full path; any other freed row is detached, so its path is
    ///     its bare name and it is nobody's child. The default is false. A cached block carries the
    ///     rows of the scan that produced it, and the library compares this option as part of the
    ///     block's scan shape, so changing it cold-scans without a <see cref="MFTLib.Index.CacheTag" /> change.
    /// </summary>
    public bool IncludeFreed { get; init; }

    /// <summary>
    ///     When set, the scan reads every non-DOS name of each file and hands each name beyond the one the file's
    ///     row carries to this sink. Null, the production setting, scans one name per file.
    /// </summary>
    internal IMftLinkRowSink? LinkRowSink { get; init; }
}
