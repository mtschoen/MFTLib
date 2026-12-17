using System.Diagnostics.CodeAnalysis;
using MFTLib.Index;

namespace VolumeAccuracy;

/// <summary>The parsed command line: one drive letter and its options.</summary>
sealed record VolumeAccuracyArguments(VolumeKey Volume, int Examples, string? ReportFile, bool CompareLastWrite,
    bool IncludeFreed)
{
    const int DefaultExamples = 5;

    internal static string Usage => string.Join(Environment.NewLine,
        "Usage: VolumeAccuracy DRIVE [--examples N] [--report PATH] [--compare-last-write] [--include-freed]",
        "  compares a directory walk of the volume with MFTLib's rows; exit 3 when a difference is unexplained");

    internal static bool TryParse(string[] arguments, [NotNullWhen(true)] out VolumeAccuracyArguments? parsed,
        [NotNullWhen(false)] out string? error)
    {
        var reader = new ArgumentReader(arguments);
        var examples = reader.Integer("--examples") ?? DefaultExamples;
        var reportFile = reader.Text("--report");
        var compareLastWrite = reader.Flag("--compare-last-write");
        var includeFreed = reader.Flag("--include-freed");
        var positionals = reader.Positionals();
        var volume = default(VolumeKey);
        error = reader.Error ?? positionals switch
        {
            not { Count: 1 } => "Expected exactly one drive letter.",
            _ when !VolumeKey.TryParse(positionals[0], out volume) => $"'{positionals[0]}' is not a drive letter.",
            _ => null
        };
        parsed = error is null
            ? new VolumeAccuracyArguments(volume, examples, reportFile, compareLastWrite, includeFreed)
            : null;
        return parsed is not null;
    }
}
