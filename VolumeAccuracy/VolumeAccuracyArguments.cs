using System.Diagnostics.CodeAnalysis;

namespace VolumeAccuracy;

/// <summary>The parsed command line: one drive letter and its options.</summary>
sealed record VolumeAccuracyArguments(string Drive, int Examples, string? ReportFile, bool CompareLastWrite,
    bool IncludeFreed)
{
    const int DefaultExamples = 5;

    internal static string Usage => string.Join(Environment.NewLine,
        "Usage: VolumeAccuracy DRIVE [--examples N] [--report PATH] [--compare-last-write] [--source local] [--include-freed]",
        "  compares a directory walk of the volume with MFTLib's rows; exit 3 when a difference is unexplained");

    internal static bool TryParse(string[] arguments, [NotNullWhen(true)] out VolumeAccuracyArguments? parsed,
        [NotNullWhen(false)] out string? error)
    {
        var reader = new ArgumentReader(arguments);
        var source = reader.Text("--source") ?? "local";
        var examples = reader.Integer("--examples") ?? DefaultExamples;
        var reportFile = reader.Text("--report");
        var compareLastWrite = reader.Flag("--compare-last-write");
        var includeFreed = reader.Flag("--include-freed");
        var positionals = reader.Positionals();
        error = reader.Error ?? positionals switch
        {
            _ when !source.Equals("local", StringComparison.OrdinalIgnoreCase) => "VolumeAccuracy requires --source local.",
            not { Count: 1 } => "Expected exactly one drive letter.",
            _ when !ArgumentReader.IsRoot(positionals[0]) => $"'{positionals[0]}' is not a drive letter.",
            _ => null
        };
        parsed = error is null
            ? new VolumeAccuracyArguments(char.ToUpperInvariant(positionals[0][0]).ToString(), examples, reportFile, compareLastWrite, includeFreed)
            : null;
        return parsed is not null;
    }
}
