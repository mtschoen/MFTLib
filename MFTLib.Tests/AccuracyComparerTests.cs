using Microsoft.VisualStudio.TestTools.UnitTesting;
using VolumeAccuracy;

namespace MFTLib.Tests;

// The accuracy check's comparison over synthetic inputs: no volume, no walk and no clock. Each test scripts what the
// walk listed, which rows MFTLib produced and what the restat says now, and checks the class every path lands in.
[TestClass]
public sealed class AccuracyComparerTests
{
    static readonly string Root = OperatingSystem.IsWindows() ? @"E:\" : "/volume";
    static readonly DateTime PassStart = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    static readonly DateTime Before = PassStart.AddDays(-1);
    static readonly DateTime After = PassStart.AddMinutes(1);

    static string At(params string[] segments) => Path.Combine([Root, .. segments]);

    static WalkEntry WalkFile(string path, long size, DateTime? lastWrite = null, FileAttributes attributes = FileAttributes.Normal) =>
        new(path, false, size, attributes, lastWrite ?? Before);

    static WalkEntry WalkDirectory(string path, FileAttributes attributes = FileAttributes.Directory) =>
        new(path, true, 0, attributes, Before);

    static MftObservation MftFile(string path, long? size, ulong record, DateTime? lastWrite = null) =>
        new(path, false, size, record, lastWrite ?? Before);

    static MftObservation MftDirectory(string path, ulong record) => new(path, true, null, record, Before);

    static EntryProbeResult Unchanged(long size = 0, uint links = 1, ulong? record = null, bool isDirectory = false) =>
        new(isDirectory, size, Before, Before, links, record);

    static AccuracyOptions Options(bool caseInsensitive = true, int examples = 5, bool compareLastWrite = false) =>
        new(Root, caseInsensitive, PassStart, examples, compareLastWrite);

    // Paths the script does not name are present and unchanged, so a parent check finds a quiet directory.
    static AccuracyReport Compare(IReadOnlyList<WalkEntry> walk, IReadOnlyList<MftObservation> mft,
        Dictionary<string, EntryProbeResult?>? probes = null, AccuracyOptions? options = null,
        IReadOnlyList<InaccessibleDirectory>? inaccessible = null)
    {
        var scripted = probes ?? [];
        return AccuracyComparer.Compare(new WalkSnapshot(walk, inaccessible ?? []), mft,
            path => scripted.TryGetValue(path, out var result) ? result : Unchanged(), options ?? Options());
    }

    static void AssertOnly(AccuracyReport report, AccuracyClass outcome, long count = 1)
    {
        foreach (var other in AccuracyClasses.All)
        {
            Assert.AreEqual(other == outcome ? count : 0, report.Count(other), AccuracyClasses.Name(other));
        }
    }

    [TestMethod]
    public void Compare_AgreeingPasses_MatchEveryPathWithNoUnexplainedDifference()
    {
        var report = Compare(
            [WalkDirectory(At("docs")), WalkFile(At("docs", "a.txt"), 100)],
            [MftDirectory(At("docs"), 20), MftFile(At("docs", "a.txt"), 100, 21)]);

        AssertOnly(report, AccuracyClass.Matched, 2);
        Assert.AreEqual(0, report.UnexplainedCount);
        Assert.AreEqual((2L, 2L), (report.MftRowCount, report.WalkEntryCount));
    }

    [TestMethod]
    public void Compare_PathsDifferingOnlyInCase_MatchWhenCaseInsensitiveAndDifferOtherwise()
    {
        IReadOnlyList<WalkEntry> walk = [WalkFile(At("A.TXT"), 1)];
        IReadOnlyList<MftObservation> mft = [MftFile(At("a.txt"), 1, 20)];

        AssertOnly(Compare(walk, mft), AccuracyClass.Matched);
        var sensitive = Compare(walk, mft, options: Options(caseInsensitive: false));
        Assert.AreEqual((1L, 1L), (sensitive.Count(AccuracyClass.WalkOnly), sensitive.Count(AccuracyClass.MftOnly)));
    }

    [TestMethod]
    public void Compare_AFileOnlyTheWalkListed_IsWalkOnlyWithItsPathAsTheExample()
    {
        var report = Compare([WalkFile(At("lost.txt"), 7)], []);

        AssertOnly(report, AccuracyClass.WalkOnly);
        Assert.AreEqual($"{At("lost.txt")} (7 bytes)", report.Examples(AccuracyClass.WalkOnly).Single());
        Assert.AreEqual(1, report.UnexplainedCount);
    }

    [TestMethod]
    [DataRow("flat", "absent now", DisplayName = "absent file in an unchanged parent directory")]
    [DataRow("missing-parent", "absent now", DisplayName = "phantom row under a parent directory that never existed")]
    [DataRow("at-root", "present now", DisplayName = "user record rendered at the root path itself")]
    public void Compare_ARowOnlyMftLibHasWhoseParentDidNotChange_IsMftLibOnly(string shape, string expectedState)
    {
        var parent = At("unopened");
        var path = shape switch
        {
            "missing-parent" => Path.Combine(parent, "ghost.bin"),
            "at-root" => Root,
            _ => At("ghost.txt")
        };
        var probes = shape switch
        {
            "missing-parent" => new Dictionary<string, EntryProbeResult?> { [path] = null, [parent] = null },
            "at-root" => new Dictionary<string, EntryProbeResult?> { [Root] = Unchanged() },
            _ => new Dictionary<string, EntryProbeResult?> { [path] = null }
        };

        var report = Compare([], [MftFile(path, 3, 30)], probes);

        AssertOnly(report, AccuracyClass.MftOnly);
        Assert.AreEqual($"{path}: record 30, file, {expectedState}", report.Examples(AccuracyClass.MftOnly).Single());
    }

    [TestMethod]
    public void Compare_MetafilesAndExtendContent_AreNtfsMetafilesOnEitherSide()
    {
        var report = Compare(
            [WalkFile(At("$Extend", "$Quota"), 0)],
            [MftDirectory(Root, 5), MftFile(At("$MFT"), 4096, 0), MftDirectory(At("$Extend"), 11), MftFile(At("$Extend", "$UsnJrnl"), 0, 40)]);

        AssertOnly(report, AccuracyClass.NtfsMetafile, 5);
    }

    [TestMethod]
    public void Compare_ARowWhosePathDoesNotStartAtTheRoot_IsADetachedRow()
    {
        var report = Compare([], [MftFile("orphan.txt", 1, 50)]);

        AssertOnly(report, AccuracyClass.DetachedRow);
        Assert.AreEqual("orphan.txt: record 50 has no path from the root", report.Examples(AccuracyClass.DetachedRow).Single());
    }

    [TestMethod]
    public void Compare_TwoRowsWithOnePath_CountTheSecondAsADuplicate()
    {
        var path = At("twice.txt");

        var report = Compare([WalkFile(path, 1)], [MftFile(path, 1, 20), MftFile(path, 1, 21)]);

        Assert.AreEqual((1L, 1L), (report.Count(AccuracyClass.Matched), report.Count(AccuracyClass.DuplicatePath)));
        Assert.AreEqual($"{path}: records 20 and 21", report.Examples(AccuracyClass.DuplicatePath).Single());
    }

    [TestMethod]
    public void Compare_TheWalkListingOnePathTwice_CountsADuplicate()
    {
        var path = At("twice.txt");

        var report = Compare([WalkFile(path, 1), WalkFile(path, 1)], [MftFile(path, 1, 20)]);

        Assert.AreEqual((1L, 1L), (report.Count(AccuracyClass.Matched), report.Count(AccuracyClass.DuplicatePath)));
    }

    [TestMethod]
    [DataRow(9L, (int)AccuracyClass.SizeMismatch, DisplayName = "the open file agrees with the walk")]
    [DataRow(5L, (int)AccuracyClass.StaleDirectoryListing, DisplayName = "the open file agrees with MFTLib")]
    public void Compare_ASizeDifference_IsSettledByTheRestat(long sizeNow, int expectedClass)
    {
        var expected = (AccuracyClass)expectedClass;
        var path = At("grown.bin");

        var report = Compare([WalkFile(path, 9)], [MftFile(path, 5, 20)], new() { [path] = Unchanged(sizeNow) });

        AssertOnly(report, expected);
        Assert.Contains($"size walk 9, MFTLib 5, now {sizeNow};", report.Examples(expected).Single());
    }

    [TestMethod]
    public void Compare_AFileWithNoKnownSizeInMftLib_IsSizeUnknown()
    {
        var path = At("sparse.bin");

        var report = Compare([WalkFile(path, 9)], [MftFile(path, null, 20)]);

        AssertOnly(report, AccuracyClass.SizeUnknown);
        Assert.Contains("MFTLib unknown", report.Examples(AccuracyClass.SizeUnknown).Single());
    }

    [TestMethod]
    public void Compare_AFileOneSideCallsADirectory_IsAKindMismatch()
    {
        var path = At("thing");

        var report = Compare([WalkFile(path, 0)], [MftDirectory(path, 20)], new() { [path] = Unchanged() });

        AssertOnly(report, AccuracyClass.KindMismatch);
        Assert.AreEqual($"{path}: walk file, MFTLib directory, now file", report.Examples(AccuracyClass.KindMismatch).Single());
    }

    [TestMethod]
    public void Compare_DifferencesOnPathsThatChangedOrVanishedAfterThePassStarted_AreVolatile()
    {
        var changed = At("changed.txt");
        var vanished = At("vanished.txt");
        var created = At("new", "created.txt");
        var deleted = At("old", "deleted.txt");

        var report = Compare(
            [WalkFile(changed, 9), WalkFile(vanished, 1), WalkFile(created, 1)],
            [MftFile(changed, 5, 20), MftFile(deleted, 1, 21)],
            new()
            {
                [changed] = new EntryProbeResult(false, 12, After, After, 1, 20),
                [vanished] = null,
                [deleted] = null,
                [At("new")] = new EntryProbeResult(true, 0, After, After, 1, 23),
                [At("old")] = new EntryProbeResult(true, 0, After, After, 1, 22)
            });

        AssertOnly(report, AccuracyClass.Volatile, 4);
        Assert.Contains(example => example.StartsWith($"{vanished}: gone", StringComparison.Ordinal), report.Examples(AccuracyClass.Volatile));
    }

    [TestMethod]
    public void Compare_AWalkOnlyLinkOfAFileMftLibListsUnderAnotherName_IsAHardLinkAlias()
    {
        var listed = At("one.txt");
        var alias = At("two.txt");
        var stranger = At("three.txt");

        var report = Compare(
            [WalkFile(alias, 4), WalkFile(listed, 4), WalkFile(stranger, 4)],
            [MftFile(listed, 4, 20)],
            new()
            {
                [listed] = Unchanged(4, links: 2, record: 20),
                [alias] = Unchanged(4, links: 2, record: 20),
                [stranger] = Unchanged(4, links: 2, record: 99)
            });

        Assert.AreEqual((1L, 1L, 1L), (report.Count(AccuracyClass.Matched), report.Count(AccuracyClass.HardLinkAlias), report.Count(AccuracyClass.WalkOnly)));
        Assert.AreEqual($"{alias}: record 20, 2 links; MFTLib lists one", report.Examples(AccuracyClass.HardLinkAlias).Single());
    }

    [TestMethod]
    public void Compare_AWalkOnlyHardLinkWithoutAVerifiedWalkedMftName_IsWalkOnly()
    {
        var linkOne = At("link-one.txt");
        var linkTwo = At("link-two.txt");
        var unopened = At("unopened");
        var phantom = Path.Combine(unopened, "ghost.txt");
        var misattributed = At("other.txt");
        var unverifiedAlias = At("unverified-alias.txt");

        var report = Compare(
            [WalkFile(linkOne, 4), WalkFile(linkTwo, 4), WalkFile(misattributed, 4), WalkFile(unverifiedAlias, 4)],
            [MftFile(phantom, 4, 20), MftFile(misattributed, 4, 30)],
            new()
            {
                [linkOne] = Unchanged(4, links: 2, record: 20),
                [linkTwo] = Unchanged(4, links: 2, record: 20),
                [phantom] = null,
                [unopened] = null,
                [misattributed] = Unchanged(4, links: 1, record: 99),
                [unverifiedAlias] = Unchanged(4, links: 2, record: 30)
            });

        Assert.AreEqual(0, report.Count(AccuracyClass.HardLinkAlias));
        Assert.AreEqual(0, report.Count(AccuracyClass.Volatile));
        Assert.AreEqual(3, report.Count(AccuracyClass.WalkOnly));
        Assert.AreEqual(1, report.Count(AccuracyClass.MftOnly));
        Assert.AreEqual(1, report.Count(AccuracyClass.Matched));
        Assert.AreEqual(4, report.UnexplainedCount);
    }

    [TestMethod]
    public void Compare_RowsUnderADirectoryTheWalkCouldNotList_AreCountedWithTheDirectory()
    {
        var locked = At("System Volume Information");

        var report = Compare(
            [WalkDirectory(locked)],
            [MftDirectory(locked, 20), MftFile(Path.Combine(locked, "tracking.log"), 10, 21)],
            inaccessible: [new InaccessibleDirectory(locked, "UnauthorizedAccessException: denied")]);

        Assert.AreEqual((1L, 1L, 1L), (report.Count(AccuracyClass.Matched), report.Count(AccuracyClass.InaccessibleDirectory), report.Count(AccuracyClass.UnderInaccessibleDirectory)));
        Assert.AreEqual($"{locked}: UnauthorizedAccessException: denied", report.Examples(AccuracyClass.InaccessibleDirectory).Single());
        Assert.AreEqual(0, report.UnexplainedCount);
    }

    [TestMethod]
    public void Compare_RowsUnderAReparsePointTheWalkDidNotDescend_AreCountedWithThePoint()
    {
        var junction = At("junction");

        var report = Compare(
            [WalkDirectory(junction, FileAttributes.Directory | FileAttributes.ReparsePoint)],
            [MftDirectory(junction, 20), MftFile(Path.Combine(junction, "inside.txt"), 1, 21)]);

        Assert.AreEqual((1L, 1L, 1L), (report.Count(AccuracyClass.Matched), report.Count(AccuracyClass.ReparsePointNotDescended), report.Count(AccuracyClass.UnderReparsePoint)));
    }

    [TestMethod]
    [DataRow(false, (int)AccuracyClass.Matched, DisplayName = "last write not compared")]
    [DataRow(true, (int)AccuracyClass.LastWriteMismatch, DisplayName = "last write compared")]
    public void Compare_ALastWriteDifference_CountsOnlyWhenAskedFor(bool compareLastWrite, int expectedClass)
    {
        var expected = (AccuracyClass)expectedClass;
        var path = At("touched.txt");

        var report = Compare([WalkFile(path, 1, Before.AddHours(-1))], [MftFile(path, 1, 20, Before.AddHours(-2))],
            new() { [path] = Unchanged(1) }, Options(compareLastWrite: compareLastWrite));

        AssertOnly(report, expected);
    }

    [TestMethod]
    public void Compare_ALastWriteDifferenceTheOpenFileAgreesWithMftLibOn_IsAStaleListing()
    {
        var path = At("touched.txt");

        var report = Compare([WalkFile(path, 1, Before.AddHours(-1))], [MftFile(path, 1, 20, Before)],
            new() { [path] = Unchanged(1) }, Options(compareLastWrite: true));

        AssertOnly(report, AccuracyClass.StaleDirectoryListing);
    }

    [TestMethod]
    public void Compare_ManyPathsInOneClass_KeepOnlyTheExampleLimit()
    {
        var report = Compare([.. Enumerable.Range(0, 7).Select(number => WalkFile(At($"f{number}.txt"), number))], [],
            options: Options(examples: 2));

        Assert.AreEqual(7, report.Count(AccuracyClass.WalkOnly));
        Assert.HasCount(2, report.Examples(AccuracyClass.WalkOnly));
    }

    [TestMethod]
    public void Compare_ALastWriteDifferenceTheOpenFileAgreesWithNeitherSideOn_IsAnUnexplainedMismatch()
    {
        var path = At("touched.txt");
        var walked = Before;
        var inIndex = Before.AddHours(-3);
        var restat = Before.AddHours(-1);

        var report = Compare([WalkFile(path, 5, walked)], [MftFile(path, 5, 20, inIndex)],
            new() { [path] = new EntryProbeResult(false, 5, restat, Before, 1, 20) },
            Options(compareLastWrite: true));

        AssertOnly(report, AccuracyClass.LastWriteMismatch);
        Assert.AreEqual(1, report.UnexplainedCount);
    }

    [TestMethod]
    public void Compare_ALastWriteDifferenceIsIgnoredUnlessRequested()
    {
        var path = At("touched.txt");

        var report = Compare([WalkFile(path, 5, Before)], [MftFile(path, 5, 20, Before.AddHours(-3))]);

        AssertOnly(report, AccuracyClass.Matched);
    }

    [TestMethod]
    public void Compare_ADirectoryOnlyTheWalkListedIsWalkOnlyAndOneOnlyMftLibListsIsMftLibOnly()
    {
        var onDisk = At("only-on-disk");
        var inIndex = At("only-in-index");

        var report = Compare([WalkDirectory(onDisk)], [MftDirectory(inIndex, 30)]);

        Assert.AreEqual($"{onDisk} (directory)", report.Examples(AccuracyClass.WalkOnly).Single());
        Assert.AreEqual($"{inIndex}: record 30, directory, present now", report.Examples(AccuracyClass.MftOnly).Single());
        Assert.AreEqual(2, report.UnexplainedCount);
    }

    [TestMethod]
    public void Compare_AWalkOnlyLinkWhoseRecordIsNoLongerBehindTheWalkedName_IsNotAnAlias()
    {
        var listed = At("one.txt");
        var alias = At("two.txt");

        var report = Compare([WalkFile(alias, 4), WalkFile(listed, 4)], [MftFile(listed, 4, 20)],
            new()
            {
                [listed] = Unchanged(4, links: 2, record: 77),
                [alias] = Unchanged(4, links: 2, record: 20)
            });

        Assert.AreEqual(0, report.Count(AccuracyClass.HardLinkAlias));
        Assert.AreEqual(1, report.Count(AccuracyClass.WalkOnly));
        Assert.AreEqual(1, report.UnexplainedCount);
    }

    [TestMethod]
    public void Compare_OnlyTheExtendDirectoryItselfAndWhatIsBelowItAreMetafiles()
    {
        var lookalike = At("$ExtendedNotes.txt");
        var below = At("$Extend", "$ObjId");

        var report = Compare(
            [WalkFile(lookalike, 1)],
            [MftDirectory(At("$Extend"), 40), MftFile(below, 0, 41), MftFile(lookalike, 1, 42)]);

        Assert.AreEqual(2, report.Count(AccuracyClass.NtfsMetafile));
        Assert.AreEqual(1, report.Count(AccuracyClass.Matched), "a name that merely starts with $Extend is a user file");
        Assert.AreEqual(0, report.UnexplainedCount);
    }

    [TestMethod]
    public void Format_AReportWithAnUnexplainedClass_ListsEveryClassItsExamplesAndFails()
    {
        var options = Options();
        var report = Compare([WalkFile(At("lost.txt"), 7), WalkFile(At("kept.txt"), 1)], [MftFile(At("kept.txt"), 1, 20)], options: options);

        var lines = AccuracyReportWriter.Format(report, options).Split(Environment.NewLine);

        Assert.AreEqual($"Accuracy check of {Root}: MFTLib scan first, then the directory walk, then one restat of each difference.", lines[0]);
        Assert.AreEqual("MFTLib live rows: 1; walk entries: 2; last-write compared: no", lines[1]);
        Assert.HasCount(AccuracyClasses.All.Count, lines.Where(line => line.EndsWith("  agreement", StringComparison.Ordinal) || line.EndsWith("  explained", StringComparison.Ordinal) || line.EndsWith("  UNEXPLAINED", StringComparison.Ordinal)));
        Assert.Contains($"{"walk-only",-30} {1,12}  UNEXPLAINED", lines);
        Assert.Contains($"{"matched",-30} {1,12}  agreement", lines);
        Assert.Contains(AccuracyReportWriter.NotCompared, lines);
        Assert.Contains("  walk-only:", lines);
        Assert.Contains($"    {At("lost.txt")} (7 bytes)", lines);
        Assert.DoesNotContain("  matched:", lines);
        Assert.Contains("Result: FAIL, 1 unexplained differences.", lines);
    }

    [TestMethod]
    public void Format_AReportWithOnlyExplainedClasses_Passes()
    {
        var options = Options(compareLastWrite: true);
        var report = Compare([], [MftFile(At("$MFT"), 1, 0)], options: options);

        var text = AccuracyReportWriter.Format(report, options);

        Assert.Contains("last-write compared: yes", text);
        Assert.Contains("Result: PASS, no unexplained differences.", text);
    }
}
