using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MFTLib.NativeInterop;

namespace MFTLib.Index;

sealed unsafe partial class BlockFile
{
    internal delegate void SpinStep(ref SpinWait spinWait);

    const int ErrorLockViolation = 33;
    const int MaximumFlushWaits = 15;
    const int MaximumFlushRetriesPerWait = 20;

    /// <summary>
    ///     Flushes the whole view in consecutive ranges of at most <see cref="FlushRangeBytes" />,
    ///     in ascending offset order, so a caller learns of progress while a large block is
    ///     written out. After each range, <paramref name="rangeFlushed" /> receives the number of
    ///     bytes flushed so far. A failed native call throws and reports nothing for its range.
    /// </summary>
    public void Flush(Action<long>? rangeFlushed)
    {
        using var access = TakeAccess();
        FlushUnderHeldAccess(rangeFlushed);
    }

    /// <summary>
    ///     The range loop of <see cref="Flush" />. The caller must already hold a
    ///     <see cref="BlockAccessScope" /> on this block for the whole call: a caller that took its
    ///     access before disposal began must not ask for a second one, which disposal would refuse
    ///     although the view is still mapped for it.
    /// </summary>
    internal void FlushUnderHeldAccess(Action<long>? rangeFlushed)
    {
        if (!Store.PersistsBlocks)
        {
            // Nothing to write out: the store keeps the only copy in memory.
            rangeFlushed?.Invoke(Length);
            return;
        }

        var rangeBytes = Hooks._flushRangeBytes;
        for (long start = 0; start < Length; start += rangeBytes)
        {
            var end = Math.Min(start + rangeBytes, Length);
            FlushRange(start, end);
            rangeFlushed?.Invoke(end);
        }
    }

    /// <summary>
    ///     Writes the whole block out with <see cref="BlockFlags.Complete" /> clear, then marks it complete with
    ///     <see cref="CommitAndMarkComplete" />, so the flag reaches the disk only after everything it vouches for. A
    ///     section opened by name has no file to commit: it is left incomplete, and its creator, which holds the file,
    ///     marks it once the writer is done. A failed flush of the data throws with the flag still clear, and an open
    ///     rejects the block. <paramref name="rangeFlushed" /> is invoked as <see cref="Flush" /> does and not again for
    ///     the header page. Only for a block that <see cref="FlushesOnCompletion" />, not yet complete, and with a
    ///     <see cref="BlockAccessScope" /> held by the caller, or no other owner, for the whole call.
    /// </summary>
    internal void FlushThenMarkComplete(Action<long>? rangeFlushed)
    {
        FlushUnderHeldAccess(rangeFlushed);
        if (_file is not null)
        {
            CommitAndMarkComplete();
        }
    }

    /// <summary>
    ///     Commits a block whose views have been flushed to the disk itself, then sets
    ///     <see cref="BlockFlags.Complete" /> and flushes the header page. The commit is needed because, in Microsoft's
    ///     words, <c>FlushViewOfFile</c> "does not flush the file metadata, and it does not wait to return until the
    ///     changes are flushed from the underlying hardware disk cache and physically written to disk": without it a power loss could
    ///     keep the header page and lose the data, or keep a file whose recorded valid length ends before the data, which
    ///     then reads as zeros. The header page is not committed again, because losing the flag only costs a scan. A
    ///     failed commit throws with the flag still clear.
    /// </summary>
    internal void CommitAndMarkComplete()
    {
        Hooks._flushFile();
        SetFlags(BlockFlags.Complete);
        FlushRange(0, BlockLayout.HeaderRegionBytes);
    }

    /// <summary>
    ///     Marks the block open for link changes under the running boot and commits the header page, so the mark is on
    ///     the disk before any change it covers. Until <see cref="FlushThenMarkClosed" /> clears it, an open under
    ///     another boot rejects the block. The caller holds a <see cref="BlockAccessScope" />.
    /// </summary>
    internal void MarkOpenForThisBoot()
    {
        Header.OpenBootIdentity = BootIdentity.Current;
        if (FlushesOnCompletion)
        {
            FlushRange(0, BlockLayout.HeaderRegionBytes);
            CommitFile();
        }
    }

    /// <summary>
    ///     Writes the whole block out, commits it, and only then clears the open mark, so a block without the mark was
    ///     wholly on the disk. The caller holds a <see cref="BlockAccessScope" /> and changes nothing meanwhile.
    /// </summary>
    internal void FlushThenMarkClosed()
    {
        if (!FlushesOnCompletion)
        {
            Header.OpenBootIdentity = 0;
            return;
        }

        FlushUnderHeldAccess(null);
        CommitFile();
        Header.OpenBootIdentity = 0;
        FlushRange(0, BlockLayout.HeaderRegionBytes);
    }

    /// <summary>
    ///     The last step before the block is released: clears an open mark with <see cref="FlushThenMarkClosed" />. A block
    ///     without one is left alone. A failed flush keeps the mark and is reported, never thrown, because the release
    ///     must go on: this boot still accepts the block, and another one scans again.
    /// </summary>
    internal void TryCloseCleanly()
    {
        if (!TryTakeAccess())
        {
            return;
        }

        try
        {
            if (Header.OpenBootIdentity != 0)
            {
                FlushThenMarkClosed();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            DiagnosticsReport.Send(Diagnostics,
                $"Could not write out block file '{Path}' before closing it: {exception.Message} It stays marked open, so an open after a restart of the machine scans again.");
        }
        finally
        {
            ReturnAccess();
        }
    }

    void CommitFile()
    {
        // A section opened by name has no file here; its creator commits it.
        if (_file is not null)
        {
            Hooks._flushFile();
        }
    }

    /// <summary>
    ///     <c>FlushFileBuffers</c> on Windows and <c>fsync</c> on Linux (<c>F_FULLFSYNC</c> on macOS), through the
    ///     runtime. The Linux manual says only that <c>msync(MS_SYNC)</c> waits for the update to complete, while
    ///     <c>fsync</c> is documented to flush the disk cache and the file's metadata, so both platforms commit here.
    /// </summary>
    void FlushFileNatively() =>
        RandomAccess.FlushToDisk(_file ?? throw new InvalidOperationException("The block has no file to flush."));

    /// <summary>
    ///     Sets header flags in one atomic operation: a watch can set <see cref="BlockFlags.CapacityExhausted" /> on a
    ///     grown block while its background flush sets <see cref="BlockFlags.Complete" />, and neither may be lost.
    /// </summary>
    internal void SetFlags(BlockFlags flags) =>
        Interlocked.Or(ref Unsafe.As<BlockFlags, uint>(ref Header.Flags), (uint)flags);

    int FlushViewRangeNatively(long start, long end)
    {
        var pointer = _base + _view.PointerOffset;
        return Kernel32.FlushViewOfFile(pointer + start, (nuint)(end - start)) ? 0 : Marshal.GetLastWin32Error();
    }

    void FlushRange(long start, long end) =>
        FlushRange(start, end, OperatingSystem.IsWindows(),
            ClassifyPlatform(OperatingSystem.IsLinux(), OperatingSystem.IsMacOS()));

    internal void FlushRange(long start, long end, bool isWindows, OSPlatform unixPlatform)
    {
        if (isWindows)
        {
            FlushViewWithRetry(start, end);
            return;
        }

        SynchronizeRange(start, end, unixPlatform);
    }

    /// <summary>
    ///     Flushes one range through <c>msync</c> with <paramref name="platform" />'s native
    ///     <c>MS_SYNC | MS_INVALIDATE</c> flags. msync needs a page-aligned address, so the range
    ///     start moves down to its page boundary. A failed call throws with its errno.
    /// </summary>
    internal void SynchronizeRange(long start, long end, OSPlatform platform)
    {
        // Match .NET 10's Unix view flush; libc needs native flags, not the runtime's PAL values.
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.IO.MemoryMappedFiles/src/System/IO/MemoryMappedFiles/MemoryMappedView.Unix.cs
        var flag = Libc.SelectSynchronousFlag(platform);
        var pageBytes = Environment.SystemPageSize;
        var alignedStart = start - (start % pageBytes);
        var error = Hooks._synchronizeViewRange(alignedStart, end, flag);
        if (error != 0)
        {
            throw new IOException($"msync failed with errno {error}.");
        }
    }

    int SynchronizeViewRangeNatively(long start, long end, int flag)
    {
        var pointer = _base + _view.PointerOffset;
        return Libc.MemorySync(pointer + start, (nuint)(end - start), flag) == 0 ? 0 : Marshal.GetLastWin32Error();
    }

    /// <summary>
    ///     Maps the operating system checks to the platform <see cref="Libc.SelectSynchronousFlag" />
    ///     understands; a platform that is neither Linux nor macOS stays unrecognized so the
    ///     selector refuses it before any native call.
    /// </summary>
    internal static OSPlatform ClassifyPlatform(bool isLinux, bool isMacOs)
    {
        if (isLinux)
        {
            return OSPlatform.Linux;
        }

        return isMacOs ? OSPlatform.OSX : OSPlatform.Create("UNRECOGNIZED");
    }

    /// <summary>
    ///     Flushes one range, retrying only <c>ERROR_LOCK_VIOLATION</c>, an intermittent NTFS
    ///     transaction log failure: the runtime's own view flush pauses for 1, 2, 4 ... ms across
    ///     <see cref="MaximumFlushWaits" /> waits of <see cref="MaximumFlushRetriesPerWait" />
    ///     attempts each, then gives up. Any other error throws at once.
    /// </summary>
    internal void FlushViewWithRetry(long start, long end)
    {
        var error = Hooks._flushViewRange(start, end);
        if (error == 0)
        {
            return;
        }

        var spinWait = default(SpinWait);
        for (var wait = 0; error == ErrorLockViolation && wait < MaximumFlushWaits; wait++)
        {
            Hooks._pauseMilliseconds(1 << wait);
            for (var retry = 0; retry < MaximumFlushRetriesPerWait; retry++)
            {
                error = Hooks._flushViewRange(start, end);
                if (error == 0)
                {
                    return;
                }

                if (error != ErrorLockViolation)
                {
                    break;
                }

                Hooks._spinOnce(ref spinWait);
            }
        }

        throw new Win32Exception(error);
    }
}
