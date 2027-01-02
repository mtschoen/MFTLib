namespace Benchmark;

// The scenario catalogue of `mft-enumeration`: every block name, which input it reads and how the report words it.
internal static class MftEnumerationScenario
{
    internal const string MftEnumerationExactName = ".git";
    internal const string MftEnumerationSubstringName = "config";
    internal const string MftEnumerationScan = "mft-enumeration-scan";
    internal const string MftEnumerationRows = "mft-enumeration-rows";
    internal const string MftEnumerationRowsOnePerFile = "mft-enumeration-rows-one-per-file";
    internal const string MftEnumerationExact = "mft-enumeration-exact-name";
    internal const string MftEnumerationSubstring = "mft-enumeration-substring-name";
    internal const string MftEnumerationRowsFiltered = "mft-enumeration-rows-filtered";
    internal const string MftEnumerationRowsExact = "mft-enumeration-rows-exact-name";
    internal const string MftEnumerationRowsSubtree = "mft-enumeration-rows-subtree";
    internal const string MftEnumerationSearchSubtree = "mft-enumeration-search-subtree";
    internal const string MftEnumerationSearchAll = "mft-enumeration-search-all";
    internal const string MftEnumerationChildrenLarge = "mft-enumeration-children-large";
    internal const string MftEnumerationExactMany = "mft-enumeration-exact-many";
    internal const string MftEnumerationSmallIndexSearchPrefix = "mft-enumeration-small-index-search-";
    internal const string MftEnumerationSmallIndexRowsPrefix = "mft-enumeration-small-index-rows-";

    /// <summary>The exact name <see cref="MftEnumerationExactMany" /> searches; the generator gives it about 3.75 percent of all records.</summary>
    internal const string MftEnumerationExactManyName = "README.md";

    /// <summary>The exact-name candidate count above which a search verifies its candidates in parallel.</summary>
    internal const long MftEnumerationParallelCandidateThreshold = 65_536;

    internal const uint DefaultExactManyRecords = 2_000_000;

    /// <summary>
    ///     Record counts of the small-index dumps: well below, just below and at the 32,768-slot threshold where
    ///     substring <c>Search</c> switches from inline to partitioned scanning, plus sizes at, just above and well
    ///     above the proposed 65,536-row D4 chunk boundary (unfiltered <c>EnumerateRows</c> is currently serial). Record
    ///     65,536 produces no row in the generated tree, so 65,538 is the first count with more slots than 65,536. The
    ///     report states the slots each dump really has.
    /// </summary>
    internal static readonly uint[] MftEnumerationSmallIndexRecords = [1_000, 30_000, 32_768, 65_536, 65_538, 70_000];

    /// <summary>The scenarios that run on the one input of the command: the generated dump or the caller's saved dump.</summary>
    internal static readonly string[] MftEnumerationScenarios =
    [
        MftEnumerationScan, MftEnumerationRows, MftEnumerationRowsOnePerFile, MftEnumerationExact,
        MftEnumerationSubstring, MftEnumerationRowsFiltered, MftEnumerationRowsExact, MftEnumerationRowsSubtree,
        MftEnumerationSearchSubtree, MftEnumerationSearchAll, MftEnumerationChildrenLarge
    ];

    /// <summary>The scenarios on one generated dump per shape, whatever input the command was given.</summary>
    internal static readonly string[] MftEnumerationSmallIndexScenarios =
    [
        .. MftEnumerationSmallIndexRecords.SelectMany(records => new[]
        {
            SmallIndexScenario(MftEnumerationSmallIndexSearchPrefix, records),
            SmallIndexScenario(MftEnumerationSmallIndexRowsPrefix, records)
        })
    ];

    internal static string SmallIndexScenario(string prefix, uint records) =>
        string.Concat(prefix, records.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static bool IsMftEnumerationScenario(string scenario) =>
        MftEnumerationScenarios.Contains(scenario) || scenario == MftEnumerationExactMany ||
        MftEnumerationSmallIndexScenarios.Contains(scenario);

    /// <summary>True when the block reports a row pass (rows and a name checksum) rather than a match count.</summary>
    internal static bool IsMftEnumerationRowPass(string scenario) =>
        scenario is MftEnumerationRows or MftEnumerationRowsOnePerFile or MftEnumerationRowsFiltered
            or MftEnumerationRowsExact or MftEnumerationRowsSubtree ||
        scenario.StartsWith(MftEnumerationSmallIndexRowsPrefix, StringComparison.Ordinal);
}
