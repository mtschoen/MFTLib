using System.ComponentModel;
using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.NativeInterop;

namespace MFTLib;

/// <summary>
///     USN change journal resizing operations over a borrowed volume handle.
/// </summary>
sealed partial class UsnJournalVolume
{
    const long MaximumRecommendedGrowthBytes = 8L * 1024 * 1024 * 1024;
    const long GrowthAlignmentBytes = 1024L * 1024;

    /// <summary>
    ///     Grows this volume's USN change journal in place via
    ///     <c>FSCTL_CREATE_USN_JOURNAL</c>: the resize keeps every existing record. Grow
    ///     only, never shrink: when the effective target maximum is at or below the current
    ///     maximum, returns <see cref="UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget" />
    ///     without issuing <c>FSCTL_CREATE_USN_JOURNAL</c>, because shrinking deletes history
    ///     every journal consumer on the volume (Windows Search, backup agents, replication)
    ///     may still need. Without <paramref name="allowAboveMaximumRecommendedSize" />, a
    ///     requested <paramref name="maximumSize" /> above <see cref="QueryMaximumRecommendedSize" />
    ///     (the smaller of 8 GiB and 5 percent of the volume's total size queried at request
    ///     time, rounded down to a multiple of 1 MiB) is clamped to that recommended cap and
    ///     reported as <see cref="UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended" />; with
    ///     <paramref name="allowAboveMaximumRecommendedSize" />, the full requested size is applied
    ///     and reported as <see cref="UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride" />.
    ///     The size asked of Windows is that target rounded up to a multiple of 1 MiB, which never
    ///     passes the cap; <see cref="UsnJournalGrowthResult.RequestedMaximumSize" /> stays the
    ///     caller's own number.
    ///     After <c>FSCTL_CREATE_USN_JOURNAL</c> succeeds, the volume's journal settings are read
    ///     back: if the read-back <see cref="UsnJournalSettings.MaximumSize" /> is not greater than
    ///     the pre-call maximum, returns <see cref="UsnJournalGrowthOutcome.Unchanged" />; if it is
    ///     greater but below the size asked of Windows, returns
    ///     <see cref="UsnJournalGrowthOutcome.GrewLessThanRequested" />. Both carry the settings the
    ///     volume kept. Requires an active journal and an elevated handle.
    /// </summary>
    /// <param name="maximumSize">Requested maximum journal size in bytes. Must be positive.</param>
    /// <param name="allocationDelta">Journal allocation granularity in bytes. Must be positive.</param>
    /// <param name="allowAboveMaximumRecommendedSize">
    ///     When true, bypasses the recommended cap and applies <paramref name="maximumSize" />
    ///     as requested; when false, clamps a request above the cap to <see cref="QueryMaximumRecommendedSize" />.
    /// </param>
    /// <returns>The classified growth outcome, the requested and maximum recommended sizes, and the journal settings Windows reports afterward.</returns>
    /// <exception cref="ObjectDisposedException">This volume has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     Either size is not positive, or the size to ask for has no multiple of 1 MiB at or above it that
    ///     fits in a <see cref="long" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The volume does not report usable capacity geometry.</exception>
    /// <exception cref="Win32Exception">
    ///     Windows rejects the disk space query or the journal creation control request.
    /// </exception>
    internal UsnJournalGrowthResult GrowUsnJournal(
        long maximumSize,
        long allocationDelta,
        bool allowAboveMaximumRecommendedSize)
    {
        ObjectDisposedException.ThrowIf(_volumeHandle.IsClosed, this);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maximumSize, 0L);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(allocationDelta, 0L);

        var maximumRecommended = QueryMaximumRecommendedSize(_volume);
        var exceedsMaximumRecommended = maximumSize > maximumRecommended;
        var effectiveMaximumSize = exceedsMaximumRecommended && !allowAboveMaximumRecommendedSize
            ? maximumRecommended
            : maximumSize;

        var current = QueryUsnJournalSettings();
        // Compared before alignment: a size the journal already holds sends nothing.
        if (current.MaximumSize >= effectiveMaximumSize)
        {
            return new UsnJournalGrowthResult
            {
                Outcome = UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget,
                RequestedMaximumSize = maximumSize,
                MaximumRecommendedSize = maximumRecommended,
                JournalSettings = current
            };
        }

        var askedMaximumSize = AlignGrowthUp(effectiveMaximumSize);

        // CREATE_USN_JOURNAL_DATA: two consecutive DWORDLONGs, maximum size then delta.
        var inBuffer = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.WriteInt64(inBuffer, 0, askedMaximumSize);
            Marshal.WriteInt64(inBuffer, 8, allocationDelta);
            var succeeded = Kernel32.Hooks._deviceIoControl(
                _volumeHandle, FsctlCreateUsnJournal, inBuffer, 16, IntPtr.Zero, 0, out _, IntPtr.Zero);
            if (!succeeded)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inBuffer);
        }

        var updated = QueryUsnJournalSettings();
        return new UsnJournalGrowthResult
        {
            Outcome = ClassifyGrowth(current.MaximumSize, askedMaximumSize, updated.MaximumSize,
                exceedsMaximumRecommended, allowAboveMaximumRecommendedSize),
            RequestedMaximumSize = maximumSize,
            MaximumRecommendedSize = maximumRecommended,
            JournalSettings = updated
        };
    }

    // NTFS has been observed to trim a size down to a 512 KiB granularity; a whole MiB leaves
    // that nothing to trim.
    static long AlignGrowthUp(long maximumSize)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            maximumSize, long.MaxValue - (long.MaxValue % GrowthAlignmentBytes));
        var remainder = maximumSize % GrowthAlignmentBytes;
        return remainder == 0 ? maximumSize : maximumSize + (GrowthAlignmentBytes - remainder);
    }

    // Judged on what the volume reads back, never on the request: NTFS can accept the control
    // request and keep less than it was asked for, or nothing more than it had.
    static UsnJournalGrowthOutcome ClassifyGrowth(
        long previousMaximumSize,
        long askedMaximumSize,
        long keptMaximumSize,
        bool exceedsMaximumRecommended,
        bool allowAboveMaximumRecommendedSize)
    {
        if (keptMaximumSize <= previousMaximumSize)
        {
            return UsnJournalGrowthOutcome.Unchanged;
        }

        if (keptMaximumSize < askedMaximumSize)
        {
            return UsnJournalGrowthOutcome.GrewLessThanRequested;
        }

        if (!exceedsMaximumRecommended)
        {
            return UsnJournalGrowthOutcome.GrewAsRequested;
        }

        return allowAboveMaximumRecommendedSize
            ? UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride
            : UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended;
    }

    internal static long QueryMaximumRecommendedSize(VolumeKey volume)
    {
        var rootPath = volume.RootDirectoryPath;
        var hresult = Kernel32.Hooks._getDiskSpaceInformation(rootPath, out var diskSpace);
        if (hresult < 0)
        {
            throw new Win32Exception(hresult);
        }

        if (diskSpace.ActualTotalAllocationUnits == 0 ||
            diskSpace.SectorsPerAllocationUnit == 0 ||
            diskSpace.BytesPerSector == 0)
        {
            throw new InvalidOperationException(
                $"Volume '{rootPath}' reported unusable disk geometry " +
                $"({diskSpace.ActualTotalAllocationUnits} allocation units, " +
                $"{diskSpace.SectorsPerAllocationUnit} sectors per unit, " +
                $"{diskSpace.BytesPerSector} bytes per sector).");
        }

        ulong totalBytes;
        try
        {
            totalBytes = checked(diskSpace.ActualTotalAllocationUnits *
                                 diskSpace.SectorsPerAllocationUnit *
                                 diskSpace.BytesPerSector);
        }
        catch (OverflowException exception)
        {
            throw new InvalidOperationException(
                $"Volume '{rootPath}' disk size overflowed 64-bit unsigned byte arithmetic.", exception);
        }

        var fivePercentBytes = totalBytes / 20UL;
        var unalignedCapBytes = Math.Min(MaximumRecommendedGrowthBytes, fivePercentBytes);
        var alignedCapBytes = unalignedCapBytes - (unalignedCapBytes % GrowthAlignmentBytes);
        if (alignedCapBytes == 0)
        {
            throw new InvalidOperationException(
                $"Volume '{rootPath}' total size ({totalBytes} bytes) is too small to compute a positive USN journal cap.");
        }

        return (long)alignedCapBytes;
    }

    const uint FsctlCreateUsnJournal = 0x000900E7;
}
