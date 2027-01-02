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

    static EntryProbeResult Unchanged(long size = 0, bool isDirectory = false) =>
        new(isDirectory, size, Before, Before);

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
    [DataRow(false, DisplayName = "the file is unchanged")]
    [DataRow(true, DisplayName = "the file disappeared after the walk (issue 1835)")]
    public void Compare_AFileWithNoKnownSizeInMftLib_IsSizeUnknown(bool vanished)
    {
        var path = At("sparse.bin");

        var report = Compare([WalkFile(path, 9)], [MftFile(path, null, 20)],
            new() { [path] = vanished ? null : Unchanged(9) });

        AssertOnly(report, AccuracyClass.SizeUnknown);
        Assert.Contains("MFTLib unknown", report.Examples(AccuracyClass.SizeUnknown).Single());
    }

    [TestMethod]
    public void Compare_AChangingFileWithUnknownSizeThatTheWalkListedAsADirectory_ReportsBoth()
    {
        var path = At("replaced");

        var report = Compare([WalkDirectory(path)], [MftFile(path, null, 20)], new() { [path] = Written });

        Assert.AreEqual(1, report.Count(AccuracyClass.SizeUnknown));
        Assert.AreEqual(1, report.Count(AccuracyClass.Volatile));
        Assert.AreEqual(1, report.UnexplainedCount);
        Assert.AreEqual(2, AccuracyClasses.All.Sum(report.Count));
    }

    [TestMethod]
    [DataRow(false, "file", DisplayName = "readable restat reports the observed kind")]
    [DataRow(true, "unreadable", DisplayName = "unreadable restat reports unreadable instead of the sentinel kind")]
    public void Compare_AFileOneSideCallsADirectory_IsAKindMismatch(bool unreadable, string expectedNow)
    {
        var path = At("thing");

        var report = Compare([WalkFile(path, 0)], [MftDirectory(path, 20)],
            new() { [path] = unreadable ? EntryProbeResult.Unreadable : Unchanged() });

        AssertOnly(report, AccuracyClass.KindMismatch);
        Assert.AreEqual($"{path}: walk file, MFTLib directory, now {expectedNow}", report.Examples(AccuracyClass.KindMismatch).Single());
    }

    [TestMethod]
    public void Compare_DifferencesOnPathsThatChangedOrVanishedAfterThePassStarted_AreVolatile()
    {
        var changed = At("changed.txt");
        var vanished = At("vanished.txt");
        var created = At("new", "created.txt");
        var rewritten = At("old", "rewritten.txt");

        var report = Compare(
            [WalkFile(changed, 9), WalkFile(vanished, 1), WalkFile(created, 1)],
            [MftFile(changed, 5, 20), MftFile(rewritten, 1, 21)],
            new()
            {
                [changed] = new EntryProbeResult(false, 12, After, After),
                [vanished] = null,
                [At("new")] = new EntryProbeResult(true, 0, After, After),
                [At("old")] = new EntryProbeResult(true, 0, After, After)
            });

        AssertOnly(report, AccuracyClass.Volatile, 4);
        Assert.Contains(example => example.StartsWith($"{vanished}: gone", StringComparison.Ordinal), report.Examples(AccuracyClass.Volatile));
    }

    [TestMethod]
    [DataRow("parent", DisplayName = "the parent directory survived and changed")]
    [DataRow("grandparent", DisplayName = "the parent was deleted too, and the directory above changed")]
    public void Compare_AScanOnlyRowGoneBelowADirectoryChangedAfterThePassStarted_IsDeletedAfterScan(string survivor)
    {
        var parent = At("old", "tree");
        var path = Path.Combine(parent, "deleted.txt");
        var changed = new EntryProbeResult(true, 0, After, After);
        var probes = new Dictionary<string, EntryProbeResult?> { [path] = null };
        if (survivor == "parent")
        {
            probes[parent] = changed;
        }
        else
        {
            probes[parent] = null;
            probes[At("old")] = changed;
        }

        var report = Compare([], [MftFile(path, 1, 21)], probes);

        AssertOnly(report, AccuracyClass.DeletedAfterScan);
        Assert.AreEqual(0, report.UnexplainedCount);
        var example = report.Examples(AccuracyClass.DeletedAfterScan).Single();
        Assert.StartsWith($"{path}: record 21, file, absent now; {(survivor == "parent" ? parent : At("old"))} changed at ", example);
    }

    [TestMethod]
    public void Compare_AScanOnlyRowGoneBelowAQuietDirectoryUnderAChangedOne_StaysUnexplained()
    {
        var path = At("busy", "quiet", "ghost.txt");

        var report = Compare([], [MftFile(path, 1, 21)], new()
        {
            [path] = null,
            [At("busy")] = new EntryProbeResult(true, 0, After, After)
        });

        AssertOnly(report, AccuracyClass.MftOnly);
    }

    [TestMethod]
    public void Compare_APathTheRestatCannotRead_IsNeverTakenForDeletedOrExplained()
    {
        var hidden = At("busy", "hidden.txt");
        var below = At("sealed", "gone.txt");
        var sized = At("sized.bin");

        var report = Compare([WalkFile(sized, 9)], [MftFile(hidden, 1, 21), MftFile(below, 1, 22), MftFile(sized, 5, 23)], new()
        {
            [hidden] = EntryProbeResult.Unreadable,
            [below] = null,
            [At("sealed")] = EntryProbeResult.Unreadable,
            [sized] = EntryProbeResult.Unreadable
        });

        Assert.AreEqual((2L, 1L), (report.Count(AccuracyClass.MftOnly), report.Count(AccuracyClass.SizeMismatch)));
        Assert.AreEqual(3, report.UnexplainedCount);
        Assert.Contains($"{hidden}: record 21, file, cannot be read now", report.Examples(AccuracyClass.MftOnly));
        Assert.Contains("now unreadable", report.Examples(AccuracyClass.SizeMismatch).Single());
    }

    [TestMethod]
    public void Compare_ASizeThatNeitherPassSawNow_IsSizeChanging()
    {
        var path = At("SYSTEM.LOG2");

        var report = Compare([WalkFile(path, 9)], [MftFile(path, 5, 20)], new() { [path] = Unchanged(12) });

        AssertOnly(report, AccuracyClass.SizeChanging);
        Assert.AreEqual(0, report.UnexplainedCount);
        Assert.Contains("size walk 9, MFTLib 5, now 12;", report.Examples(AccuracyClass.SizeChanging).Single());
    }

    [TestMethod]
    public void Compare_AChangingSizeBesideAnUnexplainedLastWrite_ReportsTheLastWrite()
    {
        var path = At("SYSTEM.LOG2");

        var report = Compare([WalkFile(path, 9, Before)], [MftFile(path, 5, 20, Before.AddHours(-3))],
            new() { [path] = new EntryProbeResult(false, 12, Before.AddHours(-1), Before) }, Options(compareLastWrite: true));

        AssertOnly(report, AccuracyClass.LastWriteMismatch);
    }

    [TestMethod]
    [DataRow("absent", DisplayName = "the path is gone from a directory changed after the pass started")]
    [DataRow("rewritten", DisplayName = "the path changed after the pass started")]
    public void Compare_TwoRecordsWithOnePathThatChangedUnderTheScan_AreReplacedDuringScan(string fate)
    {
        var path = At("state", "peer.tmp");
        var changed = new EntryProbeResult(false, 1, After, After);
        var probes = new Dictionary<string, EntryProbeResult?>
        {
            [path] = fate == "absent" ? null : changed,
            [At("state")] = new EntryProbeResult(true, 0, After, After)
        };

        var report = Compare([], [MftFile(path, 1, 20), MftFile(path, 1, 21)], probes);

        Assert.AreEqual(1, report.Count(AccuracyClass.ReplacedDuringScan));
        Assert.AreEqual(0, report.UnexplainedCount);
        Assert.AreEqual($"{path}: records 20 and 21", report.Examples(AccuracyClass.ReplacedDuringScan).Single());
    }

    [TestMethod]
    public void Compare_ARepeatedLaterRecordOnAReplacedPath_StaysADuplicate()
    {
        var path = At("state", "peer.tmp");
        var probes = new Dictionary<string, EntryProbeResult?>
        {
            [path] = new EntryProbeResult(false, 1, After, After)
        };

        var report = Compare([WalkFile(path, 1)], [MftFile(path, 1, 20), MftFile(path, 1, 21), MftFile(path, 1, 21)], probes);

        Assert.AreEqual((1L, 1L, 1L), (report.Count(AccuracyClass.Matched), report.Count(AccuracyClass.ReplacedDuringScan), report.Count(AccuracyClass.DuplicatePath)));
        Assert.AreEqual(1, report.UnexplainedCount);
        Assert.AreEqual($"{path}: records 20 and 21", report.Examples(AccuracyClass.ReplacedDuringScan).Single());
        Assert.AreEqual($"{path}: records 21 and 21", report.Examples(AccuracyClass.DuplicatePath).Single());
    }

    [TestMethod]
    [DataRow(20UL, "rewritten", DisplayName = "one record listed twice is never a replacement")]
    [DataRow(21UL, "quiet", DisplayName = "gone, but its directory did not change")]
    [DataRow(21UL, "unreadable", DisplayName = "cannot be read")]
    public void Compare_ARepeatedRowWithoutEvidenceOfAReplacement_StaysADuplicate(ulong secondRecord, string fate)
    {
        var path = At("state", "peer.tmp");
        var probes = new Dictionary<string, EntryProbeResult?>
        {
            [path] = fate switch
            {
                "rewritten" => new EntryProbeResult(false, 1, After, After),
                "unreadable" => EntryProbeResult.Unreadable,
                _ => null
            }
        };

        var report = Compare([], [MftFile(path, 1, 20), MftFile(path, 1, secondRecord)], probes);

        Assert.AreEqual((1L, 0L), (report.Count(AccuracyClass.DuplicatePath), report.Count(AccuracyClass.ReplacedDuringScan)));
    }

    static readonly EntryProbeResult Renamed = new(true, 0, Before, After);
    static readonly EntryProbeResult Written = new(true, 0, After, After);

    [TestMethod]
    public void Compare_AWalkOnlyEntryFarBelowARenamedDirectory_IsMovedAfterScan()
    {
        var path = At("home", "renamed", "docs", "specs", "design.md");

        var report = Compare([WalkFile(path, 1)], [], new()
        {
            [At("home")] = Written,
            [At("home", "renamed")] = Renamed
        });

        AssertOnly(report, AccuracyClass.MovedAfterScan);
        Assert.AreEqual(0, report.UnexplainedCount);
        Assert.StartsWith($"{path}: {At("home", "renamed")} timestamps consistent with a move (observed ", report.Examples(AccuracyClass.MovedAfterScan).Single());
    }

    [TestMethod]
    [DataRow("quiet", DisplayName = "no ancestor changed")]
    [DataRow("gained-a-child", DisplayName = "an ancestor's content changed, which also moves its last write")]
    [DataRow("attributes", DisplayName = "an ancestor changed but nothing was written into its parent")]
    [DataRow("unreadable", DisplayName = "the ancestor cannot be read")]
    public void Compare_AWalkOnlyEntryWithNoMovedAncestor_StaysWalkOnly(string shape)
    {
        var path = At("home", "folder", "docs", "specs", "design.md");
        var probes = new Dictionary<string, EntryProbeResult?>();
        switch (shape)
        {
            case "gained-a-child":
                probes[At("home")] = Written;
                probes[At("home", "folder")] = Written;
                break;
            case "attributes":
                probes[At("home", "folder")] = Renamed;
                break;
            case "unreadable":
                probes[At("home")] = Written;
                probes[At("home", "folder")] = EntryProbeResult.Unreadable;
                break;
        }

        var report = Compare([WalkFile(path, 1)], [], probes);

        AssertOnly(report, AccuracyClass.WalkOnly);
    }

    [TestMethod]
    public void Compare_AnEntryExplainedByItsDirectoryChanging_NamesThatDirectoryAndItsTime()
    {
        var walked = At("busy", "walked.txt");
        var scanned = At("busy", "scanned.txt");

        var report = Compare([WalkFile(walked, 1)], [MftFile(scanned, 1, 20)], new() { [At("busy")] = Written });

        AssertOnly(report, AccuracyClass.Volatile, 2);
        var cause = $"its directory {At("busy")} changed at {After:O}, after the first pass started";
        Assert.AreSequenceEqual([$"{walked}: {cause} (walk only)", $"{scanned}: {cause} (MFTLib only)"],
            report.Examples(AccuracyClass.Volatile).ToArray());
    }

    [TestMethod]
    public void Compare_AWalkOnlyLinkOfAFileMftLibListsUnderAnotherName_IsWalkOnly()
    {
        var listed = At("one.txt");
        var missingLink = At("two.txt");
        var bothFirst = At("both-a.txt");
        var bothSecond = At("both-b.txt");

        var report = Compare(
            [WalkFile(missingLink, 4), WalkFile(listed, 4), WalkFile(bothFirst, 9), WalkFile(bothSecond, 9)],
            [MftFile(listed, 4, 20), MftFile(bothFirst, 9, 25), MftFile(bothSecond, 9, 25)],
            new()
            {
                [listed] = Unchanged(4),
                [missingLink] = Unchanged(4),
                [bothFirst] = Unchanged(9),
                [bothSecond] = Unchanged(9)
            });

        Assert.DoesNotContain("hard-link-alias", AccuracyClasses.All.Select(AccuracyClasses.Name).ToArray());
        Assert.AreEqual((3L, 1L), (report.Count(AccuracyClass.Matched), report.Count(AccuracyClass.WalkOnly)));
        Assert.AreEqual($"{missingLink} (4 bytes)", report.Examples(AccuracyClass.WalkOnly).Single());
        Assert.AreEqual(1, report.UnexplainedCount);
    }

    [TestMethod]
    public void Compare_AWalkOnlyPathBesidePhantomAndMisattributedMftRows_IsWalkOnly()
    {
        var linkOne = At("link-one.txt");
        var linkTwo = At("link-two.txt");
        var unopened = At("unopened");
        var phantom = Path.Combine(unopened, "ghost.txt");
        var misattributed = At("other.txt");
        var unlisted = At("unlisted.txt");

        var report = Compare(
            [WalkFile(linkOne, 4), WalkFile(linkTwo, 4), WalkFile(misattributed, 4), WalkFile(unlisted, 4)],
            [MftFile(phantom, 4, 20), MftFile(misattributed, 4, 30)],
            new()
            {
                [linkOne] = Unchanged(4),
                [linkTwo] = Unchanged(4),
                [phantom] = null,
                [unopened] = null,
                [misattributed] = null,
                [unlisted] = Unchanged(4)
            });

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
            new() { [path] = new EntryProbeResult(false, 5, restat, Before) },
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
