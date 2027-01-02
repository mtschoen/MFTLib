using System.Globalization;

namespace VolumeAccuracy;

/// <summary>
///     Compares MFTLib's live rows of a volume with a directory walk of the same volume and classifies every path's
///     comparison outcome in <see cref="AccuracyClass" />, alongside obstacle counts for reparse-point and inaccessible
///     directories and any duplicate paths. Paths are keyed by their full text (without a trailing separator) under the
///     options' case rule. Only differences are looked at again, through <paramref name="probe" />,
///     once per path, so a change between the passes can explain differences without hiding an unknown file size.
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
        var seenRecords = new Dictionary<string, HashSet<ulong>>(options.Comparer);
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
                var first = byPath[key];
                if (!seenRecords.TryGetValue(key, out var records))
                {
                    records = [first.RecordNumber];
                    seenRecords[key] = records;
                }

                ClassifyRepeatedRow(first, row, key, records.Add(row.RecordNumber));
            }
        }

        return byPath;
    }

    // Two distinct records under one name is what a raw read sees when a file is replaced while it reads: explained
    // only when the file system shows that the name did change under the run and the record number was not already seen.
    void ClassifyRepeatedRow(MftObservation first, MftObservation second, string key, bool isNewRecord)
    {
        var now = Probe(second.Path);
        var replaced = isNewRecord
                       && (now is null ? ChangedSurvivingAncestor(key) is not null : ChangedSincePassStart(now));
        var priorRecord = isNewRecord ? first.RecordNumber : second.RecordNumber;
        _report.Add(replaced ? AccuracyClass.ReplacedDuringScan : AccuracyClass.DuplicatePath,
            $"{second.Path}: records {priorRecord} and {second.RecordNumber}");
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
            if (row is { IsDirectory: false, Size: null })
            {
                _report.Add(AccuracyClass.SizeUnknown, $"{entry.Path}: MFTLib unknown size in record {row.RecordNumber}");
            }

            if (differences is not [AccuracyClass.SizeUnknown])
            {
                _report.Add(AccuracyClass.Volatile, $"{entry.Path}: {DescribeChange(now)} after the first pass started");
            }

            return;
        }

        // Heuristic: three distinct sizes suggest a file growing without moving its timestamps (limit: a stale listing
        // plus an incorrect MFTLib size also yields three distinct sizes).
        var sizeChanging = differences.Contains(AccuracyClass.SizeMismatch) && !now.IsUnreadable && !now.IsDirectory
                           && now.Size != entry.Size && now.Size != row.Size;
        var result = differences
            .Where(outcome => !(sizeChanging && outcome is AccuracyClass.SizeMismatch) && !RestatAgreesWithMft(outcome, row, now))
            .DefaultIfEmpty(sizeChanging ? AccuracyClass.SizeChanging : AccuracyClass.StaleDirectoryListing)
            .First();
        _report.Add(result, DescribePair(entry, row, now));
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
        if (VolatileReason(now, key) is { } reason)
        {
            _report.Add(AccuracyClass.Volatile, $"{entry.Path}: {reason} (walk only)");
        }
        else if (MovedAncestor(key) is { } moved)
        {
            _report.Add(AccuracyClass.MovedAfterScan, string.Create(CultureInfo.InvariantCulture,
                $"{entry.Path}: {moved.Path} timestamps consistent with a move (observed {moved.Now.LatestChangeUtc:O})"));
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
        var description = $"{row.Path}: record {row.RecordNumber}, {Kind(row.IsDirectory)}";
        if (now is null && ChangedSurvivingAncestor(key) is { } ancestor)
        {
            _report.Add(AccuracyClass.DeletedAfterScan, string.Create(CultureInfo.InvariantCulture,
                $"{description}, absent now; {ancestor.Path} changed at {ancestor.Now.LatestChangeUtc:O}"));
            return;
        }

        if (now is not null && VolatileReason(now, key) is { } reason)
        {
            _report.Add(AccuracyClass.Volatile, $"{row.Path}: {reason} (MFTLib only)");
            return;
        }

        var state = now switch
        {
            null => "absent now",
            { IsUnreadable: true } => "cannot be read now",
            _ => "present now"
        };
        _report.Add(AccuracyClass.MftOnly, $"{description}, {state}");
    }

    // The nearest directory above an absent path that is still there, if it changed during the run: removing anything
    // below it (the path itself, or a directory on the way to it) moves its change time.
    (string Path, EntryProbeResult Now)? ChangedSurvivingAncestor(string key)
    {
        for (var parent = Path.GetDirectoryName(key); parent is not null && IsUnderRoot(Key(parent)); parent = Path.GetDirectoryName(parent))
        {
            if (Probe(parent) is { } now)
            {
                return ChangedSincePassStart(now) ? (parent, now) : null;
            }
        }

        return null;
    }

    // Why a path only one pass listed counts as changed under the run, naming whose change time says so: the path's
    // own, or its directory's (a create, delete or rename inside a directory moves that directory's change time).
    string? VolatileReason(EntryProbeResult? now, string key)
    {
        if (now is null || ChangedSincePassStart(now))
        {
            return $"{DescribeChange(now)} after the first pass started";
        }

        var parent = Path.GetDirectoryName(key);
        return parent is not null && IsUnderRoot(Key(parent)) && Probe(parent) is { } above && ChangedSincePassStart(above)
            ? string.Create(CultureInfo.InvariantCulture,
                $"its directory {parent} changed at {above.LatestChangeUtc:O}, after the first pass started")
            : null;
    }

    // Renaming or moving a directory takes its whole subtree to new paths without touching a descendant. The moved
    // directory gets a new change time and keeps its old last write; the directory receiving it is written. A directory
    // that merely gained or lost a child has a new last write, so a busy ancestor explains nothing here.
    (string Path, EntryProbeResult Now)? MovedAncestor(string key)
    {
        for (var moved = Path.GetDirectoryName(key); moved is not null; moved = Path.GetDirectoryName(moved))
        {
            var into = Path.GetDirectoryName(moved);
            if (into is null || !IsUnderRoot(Key(into)))
            {
                break;
            }

            if (Probe(moved) is { } now && ChangedSincePassStart(now) && now.LastWriteTimeUtc < options.PassStartUtc
                && Probe(into) is { } receiving && receiving.LastWriteTimeUtc >= options.PassStartUtc)
            {
                return (moved, now);
            }
        }

        return null;
    }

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
            var kindNow = now.IsUnreadable ? "unreadable" : Kind(now.IsDirectory);
            return $"{entry.Path}: walk {Kind(entry.IsDirectory)}, MFTLib {Kind(row.IsDirectory)}, now {kindNow}";
        }

        var size = row.Size?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        var sizeNow = now.IsUnreadable ? "unreadable" : now.Size.ToString(CultureInfo.InvariantCulture);
        var lastWriteNow = now.IsUnreadable ? "unreadable" : now.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture);
        return string.Create(CultureInfo.InvariantCulture,
            $"{entry.Path}: size walk {entry.Size}, MFTLib {size}, now {sizeNow}; last write walk {entry.LastWriteTimeUtc:O}, MFTLib {row.LastWriteTimeUtc:O}, now {lastWriteNow}");
    }

    static string Kind(bool isDirectory) => isDirectory ? "directory" : "file";
}
