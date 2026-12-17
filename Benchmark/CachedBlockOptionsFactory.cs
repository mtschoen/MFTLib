using MFTLib.Index;

namespace Benchmark;

internal static class CachedBlockOptionsFactory
{
    /// <summary>
    ///     Options that open a cached block by the identity stored in it, on any machine: the producer is forced to the
    ///     block's, and the volume facts report the stored serial and root directory instead of the host's drives.
    /// </summary>
    internal static FileIndexOptions Create(RootKey root, string rootDirectory, ulong volumeSerial,
        ProducerKind producer)
    {
        VolumeKey? volume = root.TryGetVolume(out var volumeKey) ? volumeKey : null;
        return new FileIndexOptions
        {
            Root = root,
            Producer = producer == ProducerKind.Mft ? ProducerSelection.MftOnly : ProducerSelection.WalkOnly,
            VolumeFacts = (_, _) => new VolumeFacts(true, volume, rootDirectory, volumeSerial, true, DriveType.Fixed,
                "NTFS")
        };
    }
}
