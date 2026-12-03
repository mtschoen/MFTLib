using System.Globalization;

namespace SampleProgram.Direct;

/// <summary>
///     Compares MFTLib's live rows of a volume with a directory walk of the same volume and classifies every path's
///     comparison outcome in <see cref="AccuracyClass" />, alongside obstacle counts for reparse-point and inaccessible
///     directories and any duplicate paths. Paths are keyed by their full text (without a trailing separator) under the
///     options' case rule. Only differences and hard-link candidates are looked at again, through <paramref name="probe" />,
///     once per path, so a path that changed between the passes is reported as volatile rather than as a defect.
/// </summary>
internal sealed class AccuracyComparer(AccuracyOptions options, Func<string, EntryProbeResult?> probe)
{
    // Records 0 to 15 are the NTFS metafiles ($MFT, $LogFile, the root directory itself, $Extend and their reserved
    // neighbours); directory listings never show them.
    const ulong FirstUserRecord = 16;
    const string ExtendDirectoryName = "$Extend";

    readonly AccuracyReport _report = new(options.ExampleLimit);
    readonly Dictionary<string, EntryProbeResult?> _probes = new(options.Comparer);
    readonly string _rootKey = Key(options.RootPath);
    readonly HashSet<string> _inaccessible = new(options.Comparer);
    readonly HashSet<string> _reparseDirectories = new(options.Comparer);
    readonly Dictionary<ulong, string> _walkedMftPaths = [];

    internal static AccuracyReport Compare(WalkSnapshot walk, IEnumerable<MftObservation> mftRows,
        Func<string, EntryProbeResult?> probe, AccuracyOptions options)
    {
        return new AccuracyComparer(options, probe).Run(walk, mftRows);
    }

    AccuracyReport Run(WalkSnapshot walk, IEnumerable<MftObservation> mftRows)
    {
        var mftByPath = IndexMftRows(mftRows);
        IndexWalkObstacles(walk);
        var walked = new HashSet<string>(options.Comparer);
        var walkOnly = new List<(WalkEntry Entry, string Key)>();
        foreach (var entry in walk.Entries)
        {
            var key = Key(entry.Path);
            if (!walked.Add(key))
            {
                _report.Add(AccuracyClass.DuplicatePath, $"{entry.Path}: listed twice by the walk");
                continue;
            }

            if (mftByPath.Remove(key, out var row))
            {
                _walkedMftPaths[row.RecordNumber] = entry.Path;
                ComparePair(entry, row);
            }
            else
            {
                walkOnly.Add((entry, key));
            }
        }

        foreach (var (entry, key) in walkOnly)
        {
            ClassifyWalkOnly(entry, key);
        }

        foreach (var (key, row) in mftByPath)
        {
            ClassifyMftOnly(row, key);
        }

        return _report;
    }

    Dictionary<string, MftObservation> IndexMftRows(IEnumerable<MftObservation> mftRows)
    {
        var byPath = new Dictionary<string, MftObservation>(options.Comparer);
        foreach (var row in mftRows)
        {
            _report.MftRowCount++;
            var key = Key(row.Path);
            if (!IsUnderRoot(key))
            {
                _report.Add(AccuracyClass.DetachedRow, $"{row.Path}: record {row.RecordNumber} has no path from the root");
            }
            else if (row.RecordNumber < FirstUserRecord || IsUnderExtend(key))
            {
                _report.Add(AccuracyClass.NtfsMetafile, row.Path);
            }
            else if (!byPath.TryAdd(key, row))
            {
                _report.Add(AccuracyClass.DuplicatePath, $"{row.Path}: records {byPath[key].RecordNumber} and {row.RecordNumber}");
            }
        }

        return byPath;
    }

    void IndexWalkObstacles(WalkSnapshot walk)
    {
        _report.WalkEntryCount = walk.Entries.Count;
        foreach (var directory in walk.Inaccessible)
        {
            _inaccessible.Add(Key(directory.Path));
            _report.Add(AccuracyClass.InaccessibleDirectory, $"{directory.Path}: {directory.Reason}");
        }

        foreach (var entry in walk.Entries.Where(entry => entry is { IsDirectory: true, IsReparsePoint: true }))
        {
            _reparseDirectories.Add(Key(entry.Path));
            _report.Add(AccuracyClass.ReparsePointNotDescended, entry.Path);
        }
    }

    void ComparePair(WalkEntry entry, MftObservation row)
    {
        var differences = Differences(entry, row);
        if (differences.Count == 0)
        {
            _report.Add(AccuracyClass.Matched, entry.Path);
            return;
        }

        var now = Probe(entry.Path);
        if (now is null || ChangedSincePassStart(now))
        {
            _report.Add(AccuracyClass.Volatile, $"{entry.Path}: {DescribeChange(now)} after the first pass started");
            return;
        }

        var unexplained = differences.FirstOrDefault(outcome => !RestatAgreesWithMft(outcome, row, now));
        var example = DescribePair(entry, row, now);
        _report.Add(unexplained is AccuracyClass.Matched ? AccuracyClass.StaleDirectoryListing : unexplained, example);
    }

    // The aspects in which the walk's listing and the MFTLib row disagree, most fundamental first. An MFTLib file with
    // no known size is its own class: there is nothing to compare.
    List<AccuracyClass> Differences(WalkEntry entry, MftObservation row)
    {
        if (entry.IsDirectory != row.IsDirectory)
        {
            return [AccuracyClass.KindMismatch];
        }

        var differences = new List<AccuracyClass>();
        if (!row.IsDirectory && row.Size is null)
        {
            differences.Add(AccuracyClass.SizeUnknown);
        }
        else if (!row.IsDirectory && row.Size != entry.Size)
        {
            differences.Add(AccuracyClass.SizeMismatch);
        }

        if (options.CompareLastWrite && row.LastWriteTimeUtc is { } lastWrite && lastWrite != entry.LastWriteTimeUtc)
        {
            differences.Add(AccuracyClass.LastWriteMismatch);
        }

        return differences;
    }

    // A listing can lag the file (NTFS refreshes a directory entry's size and times lazily, and only for the link
    // used), so a difference the open file itself does not show is a stale listing, not an MFTLib defect.
    static bool RestatAgreesWithMft(AccuracyClass outcome, MftObservation row, EntryProbeResult now) => outcome switch
    {
        AccuracyClass.SizeMismatch => now.Size == row.Size,
        AccuracyClass.LastWriteMismatch => now.LastWriteTimeUtc == row.LastWriteTimeUtc,
        _ => false
    };

    void ClassifyWalkOnly(WalkEntry entry, string key)
    {
        if (IsUnderExtend(key))
        {
            _report.Add(AccuracyClass.NtfsMetafile, entry.Path);
            return;
        }

        var now = Probe(entry.Path);
        if (now is null || ChangedSincePassStart(now) || ParentChanged(key))
        {
            _report.Add(AccuracyClass.Volatile, $"{entry.Path}: {DescribeChange(now)} after the first pass started (walk only)");
        }
        else if (now is { LinkCount: > 1, RecordNumber: { } record } && HasVerifiedMftName(record))
        {
            _report.Add(AccuracyClass.HardLinkAlias, $"{entry.Path}: record {record}, {now.LinkCount} links; MFTLib lists one");
        }
        else
        {
            _report.Add(AccuracyClass.WalkOnly, entry.IsDirectory ? $"{entry.Path} (directory)" : $"{entry.Path} ({entry.Size} bytes)");
        }
    }

    void ClassifyMftOnly(MftObservation row, string key)
    {
        if (HasAncestorIn(key, _inaccessible))
        {
            _report.Add(AccuracyClass.UnderInaccessibleDirectory, row.Path);
            return;
        }

        if (HasAncestorIn(key, _reparseDirectories))
        {
            _report.Add(AccuracyClass.UnderReparsePoint, row.Path);
            return;
        }

        var now = Probe(row.Path);
        if ((now is not null && ChangedSincePassStart(now)) || ParentChanged(key))
        {
            _report.Add(AccuracyClass.Volatile, $"{row.Path}: {DescribeChange(now)} after the first pass started (MFTLib only)");
            return;
        }

        var state = now is null ? "absent now" : "present now";
        _report.Add(AccuracyClass.MftOnly, $"{row.Path}: record {row.RecordNumber}, {(row.IsDirectory ? "directory" : "file")}, {state}");
    }

    // A create, delete or rename inside a directory moves the directory's own change time.
    bool ParentChanged(string key)
    {
        var parent = Path.GetDirectoryName(key);
        if (parent is null || !IsUnderRoot(Key(parent)))
        {
            return false;
        }

        var now = Probe(parent);
        return now is not null && ChangedSincePassStart(now);
    }

    bool HasVerifiedMftName(ulong record) =>
        _walkedMftPaths.TryGetValue(record, out var path) && Probe(path)?.RecordNumber == record;

    bool ChangedSincePassStart(EntryProbeResult now) => now.LatestChangeUtc >= options.PassStartUtc;

    EntryProbeResult? Probe(string path)
    {
        if (!_probes.TryGetValue(path, out var result))
        {
            _probes[path] = result = probe(path);
        }

        return result;
    }

    bool HasAncestorIn(string key, HashSet<string> directories)
    {
        for (var parent = Path.GetDirectoryName(key); parent is not null && IsUnderRoot(Key(parent)); parent = Path.GetDirectoryName(parent))
        {
            if (directories.Contains(Key(parent)))
            {
                return true;
            }
        }

        return false;
    }

    bool IsUnderRoot(string key) => key.Equals(_rootKey, options.Comparison) || key.StartsWith(RootPrefix, options.Comparison);

    bool IsUnderExtend(string key)
    {
        var extend = RootPrefix + ExtendDirectoryName;
        return key.Equals(extend, options.Comparison) || key.StartsWith(extend + Path.DirectorySeparatorChar, options.Comparison);
    }

    string RootPrefix => Path.EndsInDirectorySeparator(_rootKey) ? _rootKey : _rootKey + Path.DirectorySeparatorChar;

    static string Key(string path) => Path.TrimEndingDirectorySeparator(path);

    static string DescribeChange(EntryProbeResult? now) => now is null
        ? "gone"
        : string.Create(CultureInfo.InvariantCulture, $"changed at {now.LatestChangeUtc:O}");

    static string DescribePair(WalkEntry entry, MftObservation row, EntryProbeResult now)
    {
        if (entry.IsDirectory != row.IsDirectory)
        {
            return $"{entry.Path}: walk {Kind(entry.IsDirectory)}, MFTLib {Kind(row.IsDirectory)}, now {Kind(now.IsDirectory)}";
        }

        var size = row.Size?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        return string.Create(CultureInfo.InvariantCulture,
            $"{entry.Path}: size walk {entry.Size}, MFTLib {size}, now {now.Size}; last write walk {entry.LastWriteTimeUtc:O}, MFTLib {row.LastWriteTimeUtc:O}, now {now.LastWriteTimeUtc:O}");
    }

    static string Kind(bool isDirectory) => isDirectory ? "directory" : "file";
}
