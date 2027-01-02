using System.Globalization;
using System.Runtime.InteropServices;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    const string IndexQueryName = "file-0000000001";
    const string DenseIndexQueryName = "file-";

    async Task<int> RunIndexAsync(string[] arguments)
    {
        var outputIndex = Array.FindIndex(arguments, argument => argument.Equals("--out", StringComparison.OrdinalIgnoreCase));
        string? outputPath = null;
        if (outputIndex >= 0 && outputIndex + 1 < arguments.Length)
        {
            outputPath = arguments[outputIndex + 1];
            arguments = [.. arguments[..outputIndex], .. arguments[(outputIndex + 2)..]];
        }

        if ((outputIndex >= 0 && outputPath is null) ||
            !TryParseIndexArguments(arguments, out var rows, out var cacheDirectory, out var iterations,
                out var linkOptions))
        {
            await _output.WriteLineAsync(
                "Usage: Benchmark.exe index <--synthetic N|--cache-directory path> [--linked-file-share S --extra-names M] [--iterations K] [--out report.txt]").ConfigureAwait(false);
            return 1;
        }

        var report = new ReportWriter(_output);

        try
        {
            LogSystemInfo(report.Log);
            var exitCode = cacheDirectory is null
                ? await RunSyntheticIndexAsync(rows, linkOptions, iterations, report.Log)
                : await RunCachedIndexAsync(cacheDirectory, iterations, report.Log);
            if (exitCode == 0)
            {
                await report.SaveAsync(outputPath).ConfigureAwait(false);
            }

            return exitCode;
        }
        catch (Exception exception)
        {
            await _output.WriteLineAsync($"Error: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    static void LogSystemInfo(Action<string> log)
    {
        var hardware = OperatingSystem.IsWindows()
            ? SystemInfo.QueryWindowsHardware(AppContext.BaseDirectory)
            : SystemInfo.DescribeWithoutWmi();
        log("System Info");
        log($"  Commit: {GetBuildCommit()}");
        log($"  Build:   {SystemInfo.DefaultGetBuildConfiguration()}");
        log($"  OS:      {hardware.OperatingSystem} ({Environment.OSVersion.Version})");
        log($"  CPU:     {hardware.Processor}");
        log($"  Threads: {Environment.ProcessorCount}");
        if (hardware.MemoryWarning is not null)
        {
            log(hardware.MemoryWarning);
        }
        log($"  RAM:     {hardware.Memory}");
        log($"  Disk:    {hardware.DiskModel}");
        log($"  .NET:    {RuntimeInformation.FrameworkDescription}");
    }

    internal static string GetBuildCommit() =>
        ParseBuildCommit(typeof(BenchmarkRunner).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
            .Single().InformationalVersion);

    internal static string ParseBuildCommit(string informational)
    {
        var separator = informational.IndexOf('+', StringComparison.Ordinal);
        if (separator < 0 || separator == informational.Length - 1)
        {
            throw new InvalidOperationException(
                "Benchmark build has no embedded source revision; rebuild from a Git checkout.");
        }

        return informational[(separator + 1)..];
    }

    static bool TryParseIndexArguments(string[] arguments, out uint rows, out string? cacheDirectory,
        out int iterations, out SyntheticLinkOptions linkOptions)
    {
        rows = 0;
        cacheDirectory = null;
        iterations = 3;
        linkOptions = default;
        if (arguments.Length < 2 ||
            !TryReadOptionPairs(arguments.AsSpan(2), StringComparison.OrdinalIgnoreCase, defaultIterations: 3,
                out iterations, out var options) ||
            !SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: false, out linkOptions) ||
            options.Count != 0)
        {
            return false;
        }

        if (arguments[0].Equals("--cache-directory", StringComparison.OrdinalIgnoreCase))
        {
            cacheDirectory = arguments[1];
            return !string.IsNullOrWhiteSpace(cacheDirectory) && linkOptions.IsDefault;
        }

        // Both mapped spans and the UTF-16 pool must fit their existing format limits.
        return arguments[0].Equals("--synthetic", StringComparison.OrdinalIgnoreCase) &&
               uint.TryParse(arguments[1], CultureInfo.InvariantCulture, out rows) && rows > 0 &&
               rows <= 100_000_000;
    }

    async Task<int> RunSyntheticIndexAsync(uint rows, SyntheticLinkOptions linkOptions, int iterations,
        Action<string> log)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"mftlib-index-benchmark-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            WriteSyntheticIndexBlock(directory, rows, linkOptions);
            return await RunCachedIndexAsync(directory, iterations, log, syntheticRootDirectory: directory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    static void WriteSyntheticIndexBlock(string directory, uint rows, SyntheticLinkOptions linkOptions)
    {
        if (!linkOptions.HasLinks)
        {
            using var walkBlock = BlockFile.Create(new BlockFileCreateOptions
            {
                Path = Path.Combine(directory, "T-0000000000000000.mlix"),
                Root = new VolumeKey('T'),
                VolumeSerial = 0,
                ProducerKind = ProducerKind.Walk,
                SlotCapacity = BlockLayout.ComputeSlotCapacity(rows),
                NameEntryCapacity = BlockLayout.ComputeSlotCapacity(rows),
                NamePoolCapacity = BlockLayout.ComputeNamePoolCapacity(BlockLayout.ComputeSlotCapacity(rows)),
                DeltaCapacity = BlockLayout.ComputeDeltaCapacity(BlockLayout.ComputeSlotCapacity(rows)),
                ScanShape = ScanShape.ForWalk(new DirectoryWalkOptions(), RootKey.FromDirectory(directory), directory)
            });
            var walkWriter = new BlockWriter(walkBlock);
            walkWriter.TryWriteRow(0, directory, new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 0, 0, 0, 0));
            for (uint row = 1; row < rows; row++)
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"file-{row:D10}");
                walkWriter.TryWriteRow(row, name, new RowColumns(0, RowFlags.InUse, 0, row, 0, 0));
            }

            walkWriter.Complete(DateTime.UtcNow, null);
            return;
        }

        uint linkedFiles = 0;
        for (uint ordinal = 0; ordinal + 1 < rows; ordinal++)
        {
            if (linkOptions.SelectsFile(ordinal))
            {
                linkedFiles++;
            }
        }

        var linkRows = checked(linkedFiles * linkOptions.ExtraNamesPerLinkedFile);
        var slotCapacity = BlockLayout.ComputeSlotCapacity(rows + 5);
        var nameEntries = checked(slotCapacity + linkOptions.ExtraNamesPerLinkedFile);
        using var mftBlock = BlockFile.Create(new BlockFileCreateOptions
        {
            Path = Path.Combine(directory, "T-0000000000000000.mlix"),
            Root = new VolumeKey('T'),
            VolumeSerial = 0,
            ProducerKind = ProducerKind.Mft,
            RootRow = 5,
            SlotCapacity = slotCapacity,
            NameEntryCapacity = nameEntries,
            NamePoolCapacity = checked(BlockLayout.ComputeNamePoolCapacity(slotCapacity) +
                                       linkOptions.ExtraNamesPerLinkedFile * 16),
            DeltaCapacity = BlockLayout.ComputeDeltaCapacity(slotCapacity),
            LinkCapacity = linkRows,
            ScanShape = ScanShape.ForMft(includeFreed: false)
        });
        var mftWriter = new BlockWriter(mftBlock);
        mftWriter.TryWriteRow(5, ".", new RowColumns(5, RowFlags.InUse | RowFlags.Directory, 0, 0, 0, 1));
        for (uint ordinal = 0; ordinal + 1 < rows; ordinal++)
        {
            var record = 6 + ordinal;
            var name = string.Create(CultureInfo.InvariantCulture, $"file-{ordinal + 1:D10}");
            var columns = new RowColumns(5, RowFlags.InUse, 0, ordinal + 1, 0, 1);
            mftWriter.TryWriteRow(record, name, in columns);
            if (!linkOptions.SelectsFile(ordinal))
            {
                continue;
            }

            for (uint extra = 1; extra <= linkOptions.ExtraNamesPerLinkedFile; extra++)
            {
                mftWriter.TryAddLinkRow(record, SyntheticLinkOptions.LinkName(extra), in columns, out _);
            }
        }

        mftWriter.Complete(DateTime.UtcNow, null);
    }

    async Task<int> RunCachedIndexAsync(string directory, int iterations, Action<string> log,
        string? syntheticRootDirectory = null)
    {
        var cached = CacheDirectory.InspectCached(directory);
        if (cached.Count == 0)
        {
            log("Error: No cache blocks found.");
            return 1;
        }

        var exitCode = 0;
        foreach (var candidate in cached.OrderBy(candidate => candidate.File.Root))
        {
            if (candidate.Availability != CachedBlockAvailability.Available || candidate.RootDirectory is null ||
                candidate.CacheTag is not { } cacheTag || candidate.ProducerKind is not { } producer ||
                candidate.ScanShape is not { } storedShape)
            {
                log($"Error: {candidate.File.Path}: {candidate.Availability}{(candidate.Validation is { } reason ? $" ({reason})" : "")}.");
                exitCode = 1;
                continue;
            }

            // The benchmark queries with default row-shaping options, so it names a block shaped by
            // any others here. A block replaced after inspection is refused by the cache-only open,
            // which never deletes a block, and reported as a failed drive below.
            var benchmarkShape = producer == ProducerKind.Walk
                ? ScanShape.ForWalk(new DirectoryWalkOptions(), candidate.File.Root, candidate.RootDirectory)
                : ScanShape.ForMft(includeFreed: false);
            if (storedShape != benchmarkShape)
            {
                log($"Error: {candidate.File.Path}: unsupported scan shape (built with other row-shaping options); left intact.");
                exitCode = 1;
                continue;
            }

            var effectiveRootDirectory = syntheticRootDirectory ?? candidate.RootDirectory;
            var lines = new List<string>();
            await using (var index = await FileIndex.OpenAsync(CachedBlockOptionsFactory.Create(candidate.File.Root,
                effectiveRootDirectory, candidate.File.VolumeSerial, producer) with
            {
                CacheDirectory = directory,
                CacheMode = CacheMode.ExistingOnly,
                CacheTag = cacheTag
            }, CancellationToken.None))
            {
                using var borrow = index.BorrowCurrentSnapshot();
                var root = borrow.RootBlock;
                if (root is null)
                {
                    log($"Error: Root {candidate.File.Root}: {index.Status.State}.");
                    exitCode = 1;
                    continue;
                }

                PrintIndexMetrics(index, root, iterations, lines.Add);
            }

            var input = new IndexMemoryInput(candidate.File.Root.ToString(), effectiveRootDirectory,
                candidate.File.VolumeSerial, producer, cacheTag.PackedFourCc, cacheTag.Version, storedShape);
            await AppendIndexMemoryAsync(lines, directory, iterations, input, log).ConfigureAwait(false);
        }
        return exitCode;
    }

    async Task AppendIndexMemoryAsync(List<string> lines, string directory, int iterations,
        IndexMemoryInput input, Action<string> log)
    {
        var exact = await _measureMemory(
            new ScenarioMemoryRequest("exact-search", directory, iterations, input)).ConfigureAwait(false);
        var substring = await _measureMemory(
            new ScenarioMemoryRequest("substring-search", directory, iterations, input)).ConfigureAwait(false);
        var denseSubstring = await _measureMemory(
            new ScenarioMemoryRequest("dense-substring-search", directory, iterations, input)).ConfigureAwait(false);
        ScenarioMemoryResult? pending = null;
        foreach (var line in lines)
        {
            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (pending is not null)
                {
                    PrintMemory(pending, log);
                }

                pending = line switch
                {
                    "--- exact-search ---" => exact,
                    "--- substring-search ---" => substring,
                    _ => denseSubstring
                };
            }

            log(line);
        }

        if (pending is not null)
        {
            PrintMemory(pending, log);
        }
    }

    void PrintIndexMetrics(FileIndex index, RootBlock root, int iterations, Action<string> log)
    {
        var header = root.Block.Header;
        var bytes = root.Block.Length;
        log($"Root: {root.Root}");
        log($"  Rows: {header.RowCount}");
        log($"  Slot capacity: {header.SlotCapacity}");
        log($"  File bytes: {bytes}");
        log(string.Create(CultureInfo.InvariantCulture,
            $"  Name-pool bytes: {header.NamePoolUsed} ({100.0 * header.NamePoolUsed / bytes:F2}% of file)"));
        log($"  Name-pool capacity bytes: {header.NamePoolCapacity}");
        log($"  Query: {IndexQueryName} (median of {iterations} runs)");
        log($"  Dense query: {DenseIndexQueryName}");
        // Touch the mapped pages and initialize every query path before collecting warm samples.
        var exactQuery = new SearchQuery(IndexQueryName, NameMatchMode.Exact);
        var substringQuery = new SearchQuery(IndexQueryName);
        var denseSubstringQuery = new SearchQuery(DenseIndexQueryName);
        index.Search(exactQuery, CancellationToken.None);
        index.Search(substringQuery, CancellationToken.None);
        index.Search(denseSubstringQuery, CancellationToken.None);
        PrintMultiNameExactMedian(index, iterations, log);
        PrintIndexMedian("exact-search", () => index.Search(exactQuery, CancellationToken.None), iterations, log);
        PrintIndexMedian("substring-search", () => index.Search(substringQuery, CancellationToken.None), iterations,
            log, header.LiveRowCount);
        PrintIndexMedian("dense-substring-search", () => index.Search(denseSubstringQuery, CancellationToken.None),
            iterations, log, header.LiveRowCount);
    }

    internal void PrintIndexMedian(string label, Func<IReadOnlyList<FileEntry>> query, int iterations,
        Action<string> log, uint? coveredRows = null)
    {
        var samples = new double[iterations];
        var matches = 0;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var started = _timeProvider.GetTimestamp();
            matches = query().Count;
            samples[iteration] = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        }
        var median = Median(samples);
        log($"--- {label} ---");
        log(string.Create(CultureInfo.InvariantCulture, $"  Median: {median:F3} ms; Matches: {matches}"));
        log(SyntheticLinkOptions.FormatTimePerRow(median, coveredRows ?? (ulong)Math.Max(0, matches)));
    }
}
