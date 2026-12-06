using MFTLib.Index;

namespace VolumeAccuracy;

// The accuracy check: the MFTLib scan of a volume, then an independent directory walk of the same volume, then the
// comparison of the two by path, kind and size. It prints counts per class and a few examples of each, never a listing.
partial class SampleHost
{
    internal const int UnexplainedDifferencesExitCode = 3;

    // The restat of each difference; tests replace it to script what the file system says after both passes.
    internal Func<string, EntryProbeResult?> _probeEntry = EntryProbe.Probe;

    /// <summary>Opens the index and runs the check; the result is the exit code, 3 when a difference is unexplained.</summary>
    internal async Task<int> RunSourceAsync(VolumeAccuracyArguments parsed, MftIndexSource source,
        RootKey root, CancellationToken cancellationToken)
    {
        var scanStart = _timeProvider.GetUtcNow().UtcDateTime;
        await using var index = await OpenIndexAsync(source, root, cancellationToken).ConfigureAwait(false);
        return await CheckAccuracyAsync(index, parsed, scanStart, cancellationToken).ConfigureAwait(false);
    }

    async Task<int> CheckAccuracyAsync(FileIndex index, VolumeAccuracyArguments parsed, DateTime scanStartUtc, CancellationToken cancellationToken)
    {
        var rootPath = index.RootEntry(cancellationToken).Path;
        var mftRows = ReadMftRows(index, cancellationToken);
        await _output.WriteLineAsync($"Read {mftRows.Count} MFTLib rows; walking {rootPath}.").ConfigureAwait(false);
        var walk = DirectoryWalk.Run(rootPath, cancellationToken);
        var options = new AccuracyOptions(rootPath, OperatingSystem.IsWindows(), scanStartUtc, parsed.Examples, parsed.CompareLastWrite);
        var report = AccuracyComparer.Compare(walk, mftRows, _probeEntry, options);
        var text = AccuracyReportWriter.Format(report, options);
        await _output.WriteAsync(text).ConfigureAwait(false);
        if (parsed.ReportFile is { } reportFile)
        {
            var fullPath = Path.GetFullPath(reportFile);
            await File.WriteAllTextAsync(fullPath, text, cancellationToken).ConfigureAwait(false);
            await _output.WriteLineAsync($"Report written to {fullPath}").ConfigureAwait(false);
        }

        return report.UnexplainedCount == 0 ? 0 : UnexplainedDifferencesExitCode;
    }

    static List<MftObservation> ReadMftRows(FileIndex index, CancellationToken cancellationToken)
    {
        var rows = new List<MftObservation>();
        foreach (var entry in index.Enumerate(new SearchQuery(null), cancellationToken))
        {
            rows.Add(new MftObservation(entry.Path, entry.IsDirectory, entry.IsSizeKnown ? entry.Size : null,
                entry.RecordKey.RecordNumber, entry.IsLastWriteTimeKnown ? entry.LastWriteTime : null));
        }

        return rows;
    }
}
