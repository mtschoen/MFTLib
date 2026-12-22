using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.Tests.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>An entry of a one-file MFT block over the real file at a path, released with the scope.</summary>
sealed class MftEntryScope : IAsyncDisposable
{
    readonly MemoryBlockDirectory _directory = new("mftlib-preserve-block");
    readonly BlockFile _block;
    readonly RootBlock _rootBlock;

    [SupportedOSPlatform("windows")]
    public MftEntryScope(string path)
    {
        var (recordNumber, sequenceNumber) = FileReferenceProbe.Read(path);
        var volumeRoot = Path.GetPathRoot(Path.GetFullPath(path))!;
        _block = TestBlocks.Create(Path.Combine(_directory.Path, "T-0000000000000001.mlix"), ProducerKind.Mft,
            recordNumber + 1, 256, volumeSerial: PlatformVolumeFacts.ReadSerial(volumeRoot, "NTFS"));
        _block.SequenceNumbers[(int)recordNumber] = sequenceNumber;
        _rootBlock = new RootBlock(new VolumeKey('T'), _block, rootDirectoryPath: volumeRoot);
        Entry = FileEntry.Create(_rootBlock, recordNumber);
    }

    public FileEntry Entry { get; }

    /// <summary>The directory handle the block's by-id opens share.</summary>
    public VolumeReference Reference => _block.VolumeReference;

    /// <summary>Releases the block without waiting for borrows, as a finalizer does.</summary>
    public void ReleaseUnborrowed() => _rootBlock.Mapped.ReleaseUnborrowed();

    public async ValueTask DisposeAsync()
    {
        await new[] { _rootBlock }.ReleaseNowAsync();
        _block.Dispose();
        _directory.Dispose();
    }
}
