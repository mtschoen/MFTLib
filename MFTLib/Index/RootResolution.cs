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
        string? mftRefusal = null;
        if (!root.IsVolume)
        {
            hostPath = ResolveDirectory(options, root, hostPath, out mftRefusal);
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
            Kind = RootKind.LiveVolume,
            MftRefusal = mftRefusal
        };
        return options.Producer switch
        {
            ProducerSelection.WalkOnly => resolved with { Kind = RootKind.DirectoryWalk },
            ProducerSelection.MftOnly => resolved with { MftUnavailable = unavailable },
            _ when unavailable is { } reason => resolved.AsWalk(reason),
            _ => mftRefusal is null ? resolved : resolved with { Kind = RootKind.DirectoryWalk }
        };
    }

    /// <summary>
    ///     The host path a directory root is read, indexed and matched under: its final path with every junction,
    ///     symbolic link and mount point followed, so two keys for one folder resolve alike and the volume facts are
    ///     those of the volume that really holds the folder. A directory missing at open keeps the path as named (the root
    ///     settles Offline, is never rescanned and gets no resolved path; a reopen resolves it); a failed resolution, or a
    ///     final path no root can carry, keeps it too and reports the reason once to
    ///     <see cref="FileIndexOptions.Diagnostics" />. Never throws.
    /// </summary>
    /// <param name="prepared">The admitted options.</param>
    /// <param name="root">The root, for the diagnostic.</param>
    /// <param name="named">The path as named.</param>
    /// <param name="mftRefusal">
    ///     Why the path returned must not become an MFT view: the final path is known but cannot be used, so the path as
    ///     named crosses a link whose own row has no children. Null when a view may be built.
    /// </param>
    static string ResolveDirectory(FileIndexOptions prepared, RootKey root, string named, out string? mftRefusal)
    {
        mftRefusal = null;
        if (!(prepared.StatedRootPresence ?? ResolvedRoot.Exists(prepared.DirectorySource, named)))
        {
            return named;
        }

        var resolution = (prepared.FinalPath ?? PlatformFinalPath.Resolve)(named);
        if (resolution.Path is not { } finalPath)
        {
            DiagnosticsReport.Send(prepared.Diagnostics,
                $"Root {root}: its final path could not be resolved ({resolution.Failure}); the path as named is used.");
            return named;
        }

        string reason;
        try
        {
            // A final path is literal: a normalization that rewrites it names another folder.
            _ = RootKey.FromDirectory(finalPath, out var normalized);
            if (string.Equals(normalized, Path.TrimEndingDirectorySeparator(finalPath), StringComparison.Ordinal))
            {
                return normalized;
            }

            if (string.Equals(PlatformFinalPath.StripDosPrefix(named), Path.TrimEndingDirectorySeparator(finalPath),
                    DirectoryPathPolicy.Comparison))
            {
                // Named in extended-length form with no link followed: the path as named is the final path.
                return named;
            }

            reason = "normalizing it names another folder";
        }
        catch (ArgumentException exception)
        {
            reason = exception.Message;
        }

        mftRefusal = $"its final path '{finalPath}' cannot be used: {reason}";
        DiagnosticsReport.Send(prepared.Diagnostics,
            $"Root {root}: {mftRefusal}; the path as named is used, without the MFT.");
        return named;
    }
}
