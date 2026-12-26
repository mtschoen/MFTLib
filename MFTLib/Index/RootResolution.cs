namespace MFTLib.Index;

/// <summary>Resolves admitted options into a <see cref="ResolvedRoot" />: reads the volume facts once and picks the producer.</summary>
static class RootResolution
{
    internal static readonly RootResolutionHooks Hooks = new();

    internal sealed class RootResolutionHooks
    {
        int _volumeFactsOverridesAllowed;

        internal bool VolumeFactsOverridesAllowed => Volatile.Read(ref _volumeFactsOverridesAllowed) != 0;

        internal void AllowVolumeFactsOverrides() => Interlocked.Exchange(ref _volumeFactsOverridesAllowed, 1);

        internal Func<RootKey, string, VolumeFacts?>? VolumeFactsOverride
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }
    }

    /// <summary>Reads the volume facts of <paramref name="root" /> from the options' reader, the test override, or the platform.</summary>
    internal static VolumeFacts ReadVolumeFacts(FileIndexOptions prepared, RootKey root, string hostPath) =>
        prepared.VolumeFacts is { } readFacts
            ? readFacts(root, hostPath)
            : Hooks.VolumeFactsOverride?.Invoke(root, hostPath) ?? PlatformVolumeFacts.Read(root, hostPath);

    /// <summary>
    ///     Reads the facts of the volume under the root once and applies <see cref="FileIndexOptions.Producer" />.
    ///     A missing <see cref="FileIndexOptions.MftSource" /> is not a fact: it is judged last, and only by an open
    ///     that has to produce a block, so a cached MFT block still opens without a source.
    /// </summary>
    /// <param name="prepared">Options admitted by <see cref="RootKind.PrepareOpenOptions" />, with the root they name.</param>
    internal static ResolvedRoot Resolve(PreparedOpen prepared)
    {
        var options = prepared.Options;
        if (options.MftSource?.DumpIdentity is { } identity)
        {
            return new ResolvedRoot
            {
                Root = identity.Volume,
                RootDirectory = identity.Root,
                Volume = identity.Volume,
                VolumeRootDirectory = identity.Root,
                Kind = RootKind.Dump
            };
        }

        var root = prepared.Root;
        var hostPath = root.TryGetVolume(out var volumeKey) ? volumeKey.RootDirectoryPath : root.ToString();
        if (!root.IsVolume)
        {
            hostPath = ResolveDirectory(options, root, hostPath);
        }

        var facts = ReadVolumeFacts(options, root, hostPath);
        var unavailable = MftEligibility.Evaluate(in facts, hasMftSource: true);
        var resolved = new ResolvedRoot
        {
            Root = root,
            RootDirectory = root.IsVolume ? facts.VolumeRootDirectory ?? hostPath : hostPath,
            Volume = facts.Volume,
            VolumeRootDirectory = facts.VolumeRootDirectory,
            VolumeSerial = facts.VolumeSerial,
            VolumeNotReady = unavailable == MftUnavailableReason.VolumeNotReady,
            StatedPresence = options.StatedRootPresence ?? facts.IsRootPresent,
            DirectorySource = options.DirectorySource,
            Kind = RootKind.LiveVolume
        };
        return options.Producer switch
        {
            ProducerSelection.WalkOnly => resolved with { Kind = RootKind.DirectoryWalk },
            ProducerSelection.MftOnly => resolved with { MftUnavailable = unavailable },
            _ => unavailable is { } reason ? resolved.AsWalk(reason) : resolved
        };
    }

    /// <summary>
    ///     The host path a directory root is read, indexed and matched under: its final path with every junction,
    ///     symbolic link and mount point followed, so two keys for one folder resolve alike and the volume facts are
    ///     those of the volume that really holds the folder. A directory missing at open keeps the path as named (the root
    ///     settles Offline, is never rescanned and gets no resolved path; a reopen resolves it); a failed resolution keeps it too and reports the reason once to
    ///     <see cref="FileIndexOptions.Diagnostics" />. Never throws.
    /// </summary>
    static string ResolveDirectory(FileIndexOptions prepared, RootKey root, string named)
    {
        if (!(prepared.StatedRootPresence ?? ResolvedRoot.Exists(prepared.DirectorySource, named)))
        {
            return named;
        }

        var resolution = (prepared.FinalPath ?? PlatformFinalPath.Resolve)(named);
        if (resolution.Path is { } finalPath)
        {
            try
            {
                // A final path is literal: a normalization that rewrites it names another folder.
                _ = RootKey.FromDirectory(finalPath, out var normalized);
                if (string.Equals(normalized, Path.TrimEndingDirectorySeparator(finalPath), StringComparison.Ordinal))
                {
                    return normalized;
                }

                resolution = new FinalPathResolution(null, $"normalizing {finalPath} names another folder");
            }
            catch (ArgumentException exception)
            {
                resolution = new FinalPathResolution(null, exception.Message);
            }
        }

        DiagnosticsReport.Send(prepared.Diagnostics,
            $"Root {root}: its final path could not be resolved ({resolution.Failure}); the path as named is used.");
        return named;
    }
}
