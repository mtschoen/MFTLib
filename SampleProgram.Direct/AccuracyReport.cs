using System.Globalization;
using System.Text;

namespace SampleProgram.Direct;

/// <summary>The counts per class and the first few example lines of each, plus the totals each pass produced.</summary>
internal sealed class AccuracyReport(int exampleLimit)
{
    readonly Dictionary<AccuracyClass, long> _counts = [];
    readonly Dictionary<AccuracyClass, List<string>> _examples = [];

    internal long MftRowCount { get; set; }

    internal long WalkEntryCount { get; set; }

    internal long Count(AccuracyClass outcome) => _counts.GetValueOrDefault(outcome);

    internal IReadOnlyList<string> Examples(AccuracyClass outcome) =>
        _examples.TryGetValue(outcome, out var examples) ? examples : [];

    internal long UnexplainedCount => AccuracyClasses.All
        .Where(outcome => AccuracyClasses.Standing(outcome) is AccuracyStanding.Unexplained)
        .Sum(Count);

    internal void Add(AccuracyClass outcome, string example)
    {
        _counts[outcome] = Count(outcome) + 1;
        if (!_examples.TryGetValue(outcome, out var examples))
        {
            _examples[outcome] = examples = [];
        }

        if (examples.Count < exampleLimit)
        {
            examples.Add(example);
        }
    }
}

/// <summary>Renders a report as the summary table, the examples and a one-line verdict.</summary>
internal static class AccuracyReportWriter
{
    internal const string NotCompared =
        "Not compared by construction: alternate data streams (neither pass lists them as paths) and 8.3 short names (both passes use the long name).";

    internal static string Format(AccuracyReport report, AccuracyOptions options)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Accuracy check of {options.RootPath}: MFTLib scan first, then the directory walk, then one restat of each difference.");
        text.AppendLine(CultureInfo.InvariantCulture, $"MFTLib live rows: {report.MftRowCount}; walk entries: {report.WalkEntryCount}; last-write compared: {(options.CompareLastWrite ? "yes" : "no")}");
        text.AppendLine(CultureInfo.InvariantCulture, $"{"Class",-30} {"Count",12}  Standing");
        foreach (var outcome in AccuracyClasses.All)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{AccuracyClasses.Name(outcome),-30} {report.Count(outcome),12}  {StandingText(outcome)}");
        }

        text.AppendLine(NotCompared);
        text.AppendLine(CultureInfo.InvariantCulture, $"Examples (up to {options.ExampleLimit} per class, matched rows not shown):");
        foreach (var outcome in AccuracyClasses.All.Where(outcome => outcome is not AccuracyClass.Matched && report.Examples(outcome).Count > 0))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {AccuracyClasses.Name(outcome)}:");
            foreach (var example in report.Examples(outcome))
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"    {example}");
            }
        }

        var unexplained = report.UnexplainedCount;
        text.AppendLine(unexplained == 0
            ? "Result: PASS, no unexplained differences."
            : string.Create(CultureInfo.InvariantCulture, $"Result: FAIL, {unexplained} unexplained differences."));
        return text.ToString();
    }

    static string StandingText(AccuracyClass outcome) => AccuracyClasses.Standing(outcome) switch
    {
        AccuracyStanding.Agreement => "agreement",
        AccuracyStanding.Explained => "explained",
        _ => "UNEXPLAINED"
    };
}
