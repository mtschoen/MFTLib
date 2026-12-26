namespace MFTLib.Index;

/// <summary>
///     What an open resolved from its options before any cache lookup: the root, the volume under it, the producer
///     the selection picked and, when the MFT was ruled out, why. Immutable; a fallback to a walk replaces it with
///     <see cref="AsWalk" /> before the index is published to any caller.
/// </summary>
sealed record ResolvedRoot
{
    /// <summary>The root the options named, which is what <see cref="RootStatus.Root" /> reports.</summary>
    public required RootKey Root { get; init; }

    /// <summary>
    ///     The normalized host path of the root: the volume root for a volume key, the directory for a directory key,
    ///     the virtual dump root for a dump. A directory only its extended-length form names keeps that form, so every
    ///     read of the host opens the right folder; <see cref="RenderedDirectory" /> is what its rows are matched under.
    /// </summary>
    public required string RootDirectory { get; init; }

    /// <summary>The lettered volume under the root, or null when it has none.</summary>
    public VolumeKey? Volume { get; init; }

    /// <summary>The host directory the volume is rooted at, or null with no <see cref="Volume" />.</summary>
    public string? VolumeRootDirectory { get; init; }

    /// <summary>The full volume serial the file system reports, or zero when the platform reports none.</summary>
    public ulong VolumeSerial { get; init; }

    /// <summary>The known local volume was not ready at open, so its identity cannot be used for caching.</summary>
    public bool VolumeNotReady { get; init; }

    /// <summary>The selected producer and root policy, fixed for the index's life.</summary>
    public required RootKind Kind { get; init; }

    /// <summary>Why the MFT cannot serve this root; null when it can, or when a walk was asked for.</summary>
    public MftUnavailableReason? MftUnavailable { get; init; }

    /// <summary>
    ///     Why the root's own path, rather than its volume, rules out an MFT view; null when it does not. No
    ///     <see cref="MftUnavailableReason" /> describes it, so status reports it as the failure's message.
    /// </summary>
    public string? MftRefusal { get; init; }

    /// <summary>Whether the root is present, as test volume facts stated it; null asks the file system.</summary>
    public bool? StatedPresence { get; init; }

    /// <summary>Where the root's directories are read and its presence asked; null is the file system.</summary>
    public IDirectorySource? DirectorySource { get; init; }

    /// <summary>True when the root's directory exists in its directory source, or when test volume facts stated the root present.</summary>
    public bool IsPresent => StatedPresence ?? Exists(DirectorySource, RootDirectory);

    internal static bool Exists(IDirectorySource? source, string directory) =>
        (source ?? FileSystemDirectorySource.Instance).TryReadDirectory(directory, out _, out _);

    /// <summary>
    ///     The root key stored in the block header and named by the cache file: the volume for an MFT block, whatever
    ///     the view's root, and the root itself for a walk.
    /// </summary>
    public RootKey BlockRoot => Kind.ProducerKind == ProducerKind.Mft && Volume is { } volume ? volume : Root;

    /// <summary>
    ///     The root's path in the form its entry paths render: <see cref="RootDirectory" />, without the extended-length
    ///     prefix for an MFT view, whose rows render under the volume root (<c>C:\</c>).
    /// </summary>
    public string RenderedDirectory => Kind.IsLiveVolume ? PlatformFinalPath.StripDosPrefix(RootDirectory) : RootDirectory;

    /// <summary>The root that entry paths render under: the volume root for an MFT block, the walked root otherwise.</summary>
    public string RenderRootDirectory => Kind.ProducerKind == ProducerKind.Mft ? VolumeRootDirectory ?? RootDirectory : RootDirectory;

    /// <summary>The same root served by a walk because the MFT could not be used for <paramref name="reason" />.</summary>
    public ResolvedRoot AsWalk(MftUnavailableReason reason) =>
        this with { Kind = RootKind.DirectoryWalk, MftUnavailable = reason };
}
