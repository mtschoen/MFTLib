using System.ComponentModel;
using System.Runtime.Versioning;
using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     One volume's USN change journal sizing, as reported by
///     <c>FSCTL_QUERY_USN_JOURNAL</c>. The journal is a ring buffer: when producers write
///     records faster than watchers drain them and the buffer wraps, the overwritten
///     records are gone and every consumer that missed them must rescan.
/// </summary>
public readonly record struct UsnJournalSettings
{
    // The largest journal Windows keeps. https://jacobfilipp.com/MSJ/journal2.html (Microsoft Systems
    // Journal, October 1999, "Keeping an Eye on Your NTFS Drives, Part II") says MaximumSize "is limited
    // to 4GB". Measured on Windows build 26300: requests of 1024, 4095 and 4096 MiB were kept exactly;
    // 4097, 5120, 8192 and 43930 MiB all read back 4,294,967,296 bytes with exit code 0. Other builds and
    // cluster sizes are untested.
    internal const long RecommendedMaximumSizeCeilingBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>The journal's configured maximum size in bytes, used by Windows as a trimming target.</summary>
    public required long MaximumSize { get; init; }

    /// <summary>
    ///     The journal's configured allocation delta in bytes.
    /// </summary>
    public required long AllocationDelta { get; init; }

    /// <summary>
    ///     Queries the largest <see cref="MaximumSize" /> in bytes that MFTLib recommends by default
    ///     for <paramref name="volume" />: the smaller of 4 GiB and 5 percent of the volume's total size,
    ///     rounded down to a multiple of 1 MiB. The size is read from Windows at request time without
    ///     requiring administrator rights.
    /// </summary>
    /// <param name="volume">The NTFS volume to query.</param>
    /// <returns>The maximum recommended journal size in bytes before clamping.</returns>
    /// <exception cref="ArgumentException"><paramref name="volume" /> is the default (uninitialized) value.</exception>
    /// <exception cref="Win32Exception">Windows refused the volume disk-space query.</exception>
    /// <exception cref="InvalidOperationException">Windows reported unusable volume geometry, the byte count overflowed, or the volume is too small for a positive cap.</exception>
    [SupportedOSPlatform("windows")]
    public static long QueryMaximumRecommendedSize(VolumeKey volume) =>
        UsnJournalVolume.QueryMaximumRecommendedSize(volume);
}
