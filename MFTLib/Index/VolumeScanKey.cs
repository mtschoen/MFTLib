using System.Runtime.CompilerServices;

namespace MFTLib.Index;

readonly record struct VolumeScanKey(MftIndexSource? Source, BlockStore Store, VolumeKey Volume, ulong VolumeSerial,
    string? CacheDirectory, CacheTag CacheTag)
{
    public bool Equals(VolumeScanKey other) => ReferenceEquals(Source, other.Source) &&
        ReferenceEquals(Store, other.Store) && Volume == other.Volume &&
        VolumeSerial == other.VolumeSerial && DirectoryPathPolicy.Comparer.Equals(CacheDirectory, other.CacheDirectory) && CacheTag == other.CacheTag;

    public override int GetHashCode() => HashCode.Combine(Source is null ? 0 : RuntimeHelpers.GetHashCode(Source),
        RuntimeHelpers.GetHashCode(Store), Volume, VolumeSerial, CacheDirectory is null ? 0 : DirectoryPathPolicy.Comparer.GetHashCode(CacheDirectory), CacheTag);

    /// <summary><paramref name="cacheDirectoryPath" /> is the already normalized cache directory, as the open produces it.</summary>
    internal static VolumeScanKey? For(ResolvedRoot resolved, FileIndexOptions options, string cacheDirectoryPath) =>
        resolved is { Kind.IsLiveVolume: true, MftUnavailable: null, MftRefusal: null, Volume: { } volume }
            ? new VolumeScanKey(options.MftSource, options.BlockStore, volume, resolved.VolumeSerial,
                options.CacheMode == CacheMode.Disabled ? null : cacheDirectoryPath,
                options.CacheTag)
            : null;
}
