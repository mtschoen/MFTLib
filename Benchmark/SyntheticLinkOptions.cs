using System.Globalization;
using MFTLib;

namespace Benchmark;

/// <summary>
///     Hard-link generation parameters shared across synthetic benchmark workloads, plus uniform per-row timing text.
/// </summary>
internal readonly record struct SyntheticLinkOptions(
    double LinkedFileShare = 0.0,
    uint ExtraNamesPerLinkedFile = 0,
    ulong Seed = 0)
{
    const uint PartsPerMillionScale = MftSyntheticOptions.PartsPerMillionScale;

    internal bool HasLinks => ExtraNamesPerLinkedFile > 0;

    internal bool IsDefault => LinkedFileShare == 0.0 && ExtraNamesPerLinkedFile == 0 && Seed == 0;

    uint LinkedPartsPerMillion => LinkedFileShare <= 0.0
        ? 0u
        : Math.Clamp((uint)Math.Round(LinkedFileShare * PartsPerMillionScale, MidpointRounding.AwayFromZero), 1u,
            PartsPerMillionScale);

    internal bool SelectsFile(uint fileOrdinal)
    {
        var ppm = LinkedPartsPerMillion;
        if (ppm == 0 || ExtraNamesPerLinkedFile == 0)
        {
            return false;
        }

        var before = (ulong)fileOrdinal * ppm / PartsPerMillionScale;
        var after = (fileOrdinal + 1UL) * ppm / PartsPerMillionScale;
        return after > before;
    }

    internal MftSyntheticOptions ToMftSyntheticOptions() =>
        new(LinkedFileShare, ExtraNamesPerLinkedFile, Seed);

    internal static string LinkName(uint extraIndex) =>
        string.Create(CultureInfo.InvariantCulture, $"link-{extraIndex:D4}.dat");

    internal static bool TryTakeLinkOptions(Dictionary<string, string> options, bool allowSeed,
        out SyntheticLinkOptions linkOptions)
    {
        linkOptions = default;
        var hasShare = options.Remove("--linked-file-share", out var rawShare);
        var hasExtra = options.Remove("--extra-names", out var rawExtra);
        string? rawSeed = null;
        var hasSeed = allowSeed && options.Remove("--seed", out rawSeed);
        var share = 0.0;
        var extra = 0u;
        var seed = 0UL;
        if (hasShare && (!double.TryParse(rawShare, CultureInfo.InvariantCulture, out share) ||
                         !double.IsFinite(share) || share is < 0.0 or > 1.0))
        {
            return false;
        }

        if (hasExtra && (!uint.TryParse(rawExtra, CultureInfo.InvariantCulture, out extra) ||
                         extra > MftSyntheticOptions.MaximumExtraNamesPerLinkedFile))
        {
            return false;
        }

        if (hasSeed && !ulong.TryParse(rawSeed, CultureInfo.InvariantCulture, out seed))
        {
            return false;
        }

        if (hasShare != hasExtra || (share > 0.0) != (extra > 0))
        {
            return false;
        }

        linkOptions = new SyntheticLinkOptions(share, extra, seed);
        return true;
    }

    internal static string FormatTimePerRow(double totalMilliseconds, ulong rows, string label = "Time per row",
        bool indent = true)
    {
        var prefix = indent ? $"  {label}: " : $"{label}: ";
        if (rows == 0)
        {
            return prefix + "unavailable (zero rows)";
        }

        return totalMilliseconds > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{prefix}{totalMilliseconds * 1_000_000.0 / rows:F2} ns")
            : prefix + "unavailable (median is zero)";
    }
}
