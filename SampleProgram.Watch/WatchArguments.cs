using MFTLib.Index;

namespace SampleProgram.Watch;

enum WatchVerb { Scan, Watch, Rescan, Journal, Cache, ElevationStatus }

/// <summary>
///     The parsed command line: an optional verb name, then roots (drive letters or full directory paths) and the verb's
///     flags. A first argument that names no verb is a root and selects <see cref="WatchVerb.Watch" />. An index verb that
///     names no root leaves <see cref="Roots" /> empty for the host to fill from the machine.
/// </summary>
sealed partial record WatchArguments(WatchVerb Verb, IReadOnlyList<RootKey> Roots)
{
    /// <summary>How long an unattended watch runs when <c>--seconds</c> is not given; an attended one accepts commands until Enter.</summary>
    internal const int DefaultSeconds = 10;

    // Task.Delay takes at most int.MaxValue milliseconds, and the connect timeout is held to the same bound.
    const int MaximumSeconds = int.MaxValue / 1000;

    internal static string Usage =>
        "Usage: SampleProgram.Watch [verb] [root ...] [--producer automatic|mft|walk] [--connect-timeout N]" + Environment.NewLine +
        "  verbs: " + string.Join(", ", WatchVerbs.Names.Keys) + " (default watch); a root is a drive letter or a full directory path; with no root, every ready local NTFS drive" + Environment.NewLine +
        "  --producer picks how a root is read: automatic (default) scans the MFT when the volume allows it and otherwise walks, mft never walks, walk never reads the MFT and needs no elevation (except journal --maximum-size)" + Environment.NewLine +
        "  --prune-name NAME (repeatable; scan, watch, rescan) records a directory with that exact name but does not walk into it; only walked roots prune, so use --producer walk on NTFS" + Environment.NewLine +
        "  watch [--seconds N] [--cache-directory D]  (without --seconds an attended watch accepts add-root <path> until Enter, an unattended elevated or --producer walk one for " + DefaultSeconds + " seconds; an unattended run that is not elevated and not --producer walk exits 1 without watching)" + Environment.NewLine +
        "  rescan [--cache-directory D]  journal [--cache-directory D] [--maximum-recommended] [--maximum-size B --allocation-delta B [--allow-above-maximum]]  cache [--cache-directory D] [--clear]" + Environment.NewLine +
        "  cache exits 0 when listing; --clear attempts every selected block and exits 1 if any is InUse or Failed, otherwise 0" + Environment.NewLine +
        "  --connect-timeout N waits N seconds (default 30) for the elevated broker to connect; one cache directory D serves every drive and scan shape; scan never caches and refuses --cache-directory";

    // The flags each verb reads; any other flag on the command line is a usage error rather than silently ignored.
    static readonly Dictionary<WatchVerb, string[]> VerbFlags = new()
    {
        [WatchVerb.Scan] = ["--connect-timeout", "--producer", "--prune-name"],
        [WatchVerb.Watch] = ["--cache-directory", "--seconds", "--connect-timeout", "--producer", "--prune-name"],
        [WatchVerb.Rescan] = ["--cache-directory", "--connect-timeout", "--producer", "--prune-name"],
        [WatchVerb.Journal] = ["--cache-directory", "--maximum-size", "--allocation-delta", "--allow-above-maximum", "--maximum-recommended", "--connect-timeout", "--producer"],
        [WatchVerb.Cache] = ["--cache-directory", "--clear"],
        [WatchVerb.ElevationStatus] = []
    };

    /// <summary>The <c>--seconds</c> a watch runs for; null accepts commands until Enter when attended.</summary>
    internal int? Seconds { get; init; }
    /// <summary>The <c>--connect-timeout</c> in seconds the broker session waits for the elevated broker; null waits the library default.</summary>
    internal int? ConnectTimeoutSeconds { get; private init; }
    /// <summary>The <c>--producer</c> every opened root asks for.</summary>
    internal ProducerSelection Producer { get; init; } = ProducerSelection.Automatic;
    /// <summary>The <c>--prune-name</c> directory names every walked root records but does not enter.</summary>
    internal IReadOnlyList<string> PrunedDirectoryNames { get; private init; } = [];
    internal long? MaximumSize { get; init; }
    internal long? AllocationDelta { get; init; }
    internal bool AllowAboveMaximumRecommendedSize { get; init; }
    internal bool MaximumRecommended { get; init; }
    internal string? CacheDirectory { get; init; }
    internal bool Clear { get; private init; }

    /// <summary>Whether the verb opens an index, so it needs the roots it works on.</summary>
    internal bool NeedsRoots => Verb is not (WatchVerb.Cache or WatchVerb.ElevationStatus);

    // The broker asks for elevation itself. cache and elevation-status touch no volume, and a walked root reads no MFT,
    // so only journal growth, which goes through the broker whichever producer opened the root, launches one for a walk.
    internal ElevationNeed Need => this switch
    {
        { Verb: WatchVerb.Cache or WatchVerb.ElevationStatus } => ElevationNeed.None,
        { Verb: WatchVerb.Journal, MaximumSize: not null } => ElevationNeed.BrokerLaunch,
        { Producer: ProducerSelection.WalkOnly } => ElevationNeed.None,
        _ => ElevationNeed.BrokerLaunch
    };

    /// <summary>The consumer tag; the library compares row-shaping options and rebuilds a block whose shape differs.</summary>
    internal static CacheTag CacheTag => new("SMPW", 3);
}

static class WatchVerbs
{
    internal static readonly Dictionary<string, WatchVerb> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["scan"] = WatchVerb.Scan,
        ["watch"] = WatchVerb.Watch,
        ["rescan"] = WatchVerb.Rescan,
        ["journal"] = WatchVerb.Journal,
        ["cache"] = WatchVerb.Cache,
        ["elevation-status"] = WatchVerb.ElevationStatus
    };
}
