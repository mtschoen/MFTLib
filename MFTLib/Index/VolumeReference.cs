using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.NativeInterop;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Index;

/// <summary>
///     The directory handle one block's by-id opens name their volume with. The first open that needs it opens it and
///     confirms its volume serial; every later open shares it, because opening and closing a handle on the one root
///     directory per file makes concurrent opens queue in the kernel. The block owns it and closes it on release.
/// </summary>
/// <remarks>
///     No lock is held across an open: racing first uses each open a handle, one is published and the others are
///     closed by the thread that opened them. A failed open or a refused serial publishes nothing.
/// </remarks>
sealed class VolumeReference : IDisposable
{
    readonly Lock _gate = new();

    /// <summary>
    ///     Handles a remounted volume left unusable. They stay open until <see cref="Dispose" /> because another
    ///     thread may still be passing one to an open.
    /// </summary>
    readonly List<SafeFileHandle> _superseded = [];

    SafeFileHandle? _current;
    bool _disposed;

    /// <summary>The published handle, or null when the next open must bring its own to <see cref="Publish" />.</summary>
    internal SafeFileHandle? Current => Volatile.Read(ref _current);

    /// <summary>
    ///     Opens a handle on <paramref name="volume" />'s path and confirms the volume is the one scanned. The caller
    ///     owns the result until it is published.
    /// </summary>
    /// <exception cref="IOException">The path did not open, or its volume's serial is unreadable or not the expected one.</exception>
    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle OpenConfirmed(ByIdVolume volume, uint recordNumber)
    {
        var handle = Kernel32.OpenAttributesOnly(volume.AnyPathOnVolume);
        if (handle.IsInvalid)
        {
            // Read before the handle is released, because disposing it can overwrite the last error.
            var error = Marshal.GetHRForLastWin32Error();
            handle.Dispose();
            throw new IOException($"Could not open '{volume.AnyPathOnVolume}' to resolve record {recordNumber}.", error);
        }

        if (!volume.Holds(handle))
        {
            handle.Dispose();
            throw volume.WrongSerial(recordNumber);
        }

        return handle;
    }

    /// <summary>
    ///     Publishes <paramref name="opened" /> in place of <paramref name="replaced" /> (null for a first use) and
    ///     returns the handle to use. When another thread published first, <paramref name="opened" /> is closed and
    ///     that thread's handle is returned.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The block has been released; <paramref name="opened" /> is closed.</exception>
    internal SafeFileHandle Publish(SafeFileHandle opened, SafeFileHandle? replaced)
    {
        lock (_gate)
        {
            if (!_disposed && ReferenceEquals(_current, replaced))
            {
                if (replaced is not null)
                {
                    _superseded.Add(replaced);
                }

                Volatile.Write(ref _current, opened);
                return opened;
            }
        }

        opened.Dispose();
        return Current ?? throw new ObjectDisposedException(nameof(VolumeReference));
    }

    /// <summary>
    ///     Closes the handle and refuses later ones. An open already inside the kernel with the handle finishes first;
    ///     one that has not reached it fails with <see cref="ObjectDisposedException" />.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _current?.Dispose();
            Volatile.Write(ref _current, null);
            foreach (var handle in _superseded)
            {
                handle.Dispose();
            }

            _superseded.Clear();
        }
    }
}

/// <summary>The volume a by-id open resolves against.</summary>
/// <param name="Reference">The block's shared directory handle.</param>
/// <param name="AnyPathOnVolume">A directory on the volume, opened when no shared handle is published.</param>
/// <param name="ExpectedSerial">The full serial the block records, or zero when it records none.</param>
readonly record struct ByIdVolume(VolumeReference Reference, string AnyPathOnVolume, ulong ExpectedSerial)
{
    /// <summary>Whether <paramref name="handle" /> is open on the volume the block was scanned from.</summary>
    internal bool Holds(SafeFileHandle handle) =>
        Kernel32.Hooks._readVolumeSerialByHandle(handle, out var actualSerial) && actualSerial == ExpectedSerial;

    internal IOException WrongSerial(uint recordNumber) => new(
        $"The volume holding '{AnyPathOnVolume}' does not have the expected serial; record {recordNumber} was not opened.");
}
