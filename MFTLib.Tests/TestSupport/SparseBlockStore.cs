using System.ComponentModel;
using System.Runtime.InteropServices;
using MFTLib.Index;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A file-backed <see cref="BlockStore" /> that creates sparse backing files so tests exercising
///     maximum-capacity block layouts (such as the 2 GiB name-pool clamp or the slot ceiling) touch
///     only the pages they actually write, allocating negligible disk space and memory on both
///     Windows and Linux. Persistence flushes are suppressed because these blocks live only for the test.
/// </summary>
sealed partial class SparseBlockStore : BlockStore
{
    const uint FsctlSetSparse = 0x000900C4;

    readonly BlockStore _inner = FileBlockStore.Instance;

    internal override bool PersistsBlocks => false;

    internal override void PrepareDirectory(string directory) => _inner.PrepareDirectory(directory);

    internal override bool DirectoryExists(string directory) => _inner.DirectoryExists(directory);

    internal override bool Exists(string path) => _inner.Exists(path);

    internal override void RequireExists(string path) => _inner.RequireExists(path);

    internal override long? TryGetLength(string path) => _inner.TryGetLength(path);

    internal override BlockMappingParts CreateMapping(string path, long length, bool deleteOnClose)
    {
        var options = deleteOnClose && OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None;
        using var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, options);
        if (OperatingSystem.IsWindows())
        {
            if (!DeviceIoControl(stream.SafeFileHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _,
                    IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                stream.Dispose();
                throw new Win32Exception(error, $"FSCTL_SET_SPARSE failed for '{path}'.");
            }
        }

        try
        {
            stream.SetLength(length);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        var (mappedFile, view) = FileMapping.Map(stream, sectionName: null, mappingCapacity: length, viewLength: length);
        if (deleteOnClose && !OperatingSystem.IsWindows())
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                view.Dispose();
                mappedFile.Dispose();
                throw;
            }
        }

        return new BlockMappingParts(mappedFile, view);
    }

    internal override BlockMappingParts OpenMapping(string path, long length) => _inner.OpenMapping(path, length);

    internal override void Move(string source, string destination) => _inner.Move(source, destination);

    internal override void Delete(string path) => _inner.Delete(path);

    internal override IEnumerable<BlockStoreEntry> EnumerateEntries(string directory, string pattern) =>
        _inner.EnumerateEntries(directory, pattern);

    internal override IDisposable? TryAcquireOwner(string canonicalBlockPath) =>
        _inner.TryAcquireOwner(canonicalBlockPath);

    internal override bool TryReadStart(string path, Span<byte> page) => _inner.TryReadStart(path, page);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle deviceHandle, uint controlCode, IntPtr inputBuffer,
        uint inputBufferSize, IntPtr outputBuffer, uint outputBufferSize, out uint bytesReturned, IntPtr overlapped);
}
