using System.Globalization;
using MFTLib;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    async Task<int> RunIndexWriteAsync(string[] arguments)
    {
        if (!TryParseWriteArguments(arguments, out var records, out var iterations, out var uniqueNames,
                out var linkOptions))
        {
            await _output.WriteLineAsync(
                "Usage: Benchmark.exe index-write --synthetic N --iterations N --unique-names N [--linked-file-share S --extra-names M]");
            return 1;
        }

        var directory = Directory.CreateTempSubdirectory("mftlib-index-write-");
        try
        {
            await using var memory = new ScenarioMemoryCapture();
            var workload = CreateWriteWorkload(records, uniqueNames, linkOptions);
            var timings = Enumerable.Range(0, 5).Select(_ => new double[iterations]).ToArray();

            LogSystemInfo(_output.WriteLine);
            await _output.WriteLineAsync($"Input records: {records}; unique names: {uniqueNames}");
            await _output.WriteLineAsync("Names: deterministic 20-character ASCII; reused strings; 4096-row batches prepared outside timing");
            await _output.WriteLineAsync("Independent phases, not additive; fresh mappings; excludes allocation, native parse, completion and flush; one warmup");
            for (var iteration = -1; iteration < iterations; iteration++)
            {
                var measured = MeasureWritePhases(directory.FullName, workload);
                if (iteration >= 0)
                {
                    foreach (var (values, elapsed) in timings.Zip(measured))
                    {
                        values[iteration] = elapsed;
                    }
                }
            }

            string[] labels = ["Production transfer", "Name interning", "Empty-name row write", "Access scope", "UTF-16 append"];
            ulong[] rowCounts = [workload.ExpectedLiveRows, records, records, records, records];
            foreach (var ((label, values), rowCount) in labels.Zip(timings).Zip(rowCounts))
            {
                Array.Sort(values);
                var median = Median(values);
                await _output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"{label} median: {median:F3} ms (minimum {values[0]:F3}; maximum {values[^1]:F3}; n={iterations})"));
                await _output.WriteLineAsync(SyntheticLinkOptions.FormatTimePerRow(median, rowCount,
                    $"{label} time per row", indent: false));
            }

            var linkSuffix = workload.LinkRowCount > 0
                ? $"; live files: {workload.ExpectedLiveFiles}; link rows: {workload.LinkRowCount}"
                : "";
            await _output.WriteLineAsync(
                $"Live rows: {workload.ExpectedLiveRows}; name entries: {workload.ExpectedNameEntries}{linkSuffix}");
            var peaks = await memory.FinishAsync().ConfigureAwait(false);
            await _output.WriteLineAsync($"Peak private bytes: {peaks.PeakPrivateBytes}");
            await _output.WriteLineAsync($"Peak working set bytes: {peaks.PeakWorkingSetBytes}");
            await _output.WriteLineAsync($"Memory method: {peaks.Method}; whole process including input and all independent phases");
            return 0;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    sealed record WriteWorkload(
        uint Records,
        uint UniqueNames,
        IReadOnlyList<MftRecord>[] EntryBatches,
        IReadOnlyList<MftSyntheticLink>[] BaseLinkBatches,
        IReadOnlyList<MftSyntheticLink>[] ExtensionLinkBatches,
        uint LinkRowCount,
        uint ExpectedLiveRows,
        uint ExpectedLiveFiles,
        uint ExpectedNameEntries);

    double[] MeasureWritePhases(string directory, WriteWorkload workload)
    {
        var records = workload.Records;
        var batches = workload.EntryBatches;
        var result = new double[5];
        using (var block = CreateWriteBlock(directory, workload))
        {
            var writer = new BlockWriter(block);
            // Packed before the clock starts, as a native parse hands the writer its slices already packed.
            var packedSlices = PackWriteSlices(workload);
            using var source = new PackedSliceSource(packedSlices);
            var started = _timeProvider.GetTimestamp();
            var written = MftBlockRowWriter.Write(writer, source, new MftScanOptions(), null,
                CancellationToken.None);
            result[0] = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            if (written.SkippedRecordCount != 0 || block.Header.LiveRowCount != workload.ExpectedLiveRows ||
                block.NameEntryCount != workload.ExpectedNameEntries)
            {
                throw new InvalidOperationException("Production transfer did not preserve the synthetic inventory.");
            }
        }

        using (var block = CreateWriteBlock(directory, workload))
        {
            using var access = block.TakeAccess();
            var started = _timeProvider.GetTimestamp();
            foreach (var batch in batches)
            {
                foreach (var record in batch)
                {
                    if (NamePool.TryGetOrAdd(block, record.FileName, out _) != WriteRefusal.None)
                    {
                        throw new InvalidOperationException("The name interning input did not fit.");
                    }
                }
            }
            result[1] = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        }

        using (var block = CreateWriteBlock(directory, workload))
        {
            var writer = new BlockWriter(block);
            var columns = new RowColumns(5, RowFlags.InUse, 0, 0, 0, 0);
            var started = _timeProvider.GetTimestamp();
            for (uint row = 0; row < records; row++)
            {
                if (writer.TryWriteRow(row, default, in columns) != WriteRefusal.None)
                {
                    throw new InvalidOperationException("The row input did not fit.");
                }
            }
            result[2] = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            started = _timeProvider.GetTimestamp();
            for (uint row = 0; row < records; row++)
            {
                using var access = block.TakeAccess();
            }
            result[3] = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        }

        // The pre-dedup writer copied every spelling as UTF-16. This isolates that append algorithm,
        // not the former complete writer or format, and retains all copies to prevent dead-store removal.
        var characters = new char[checked((int)records * 20)];
        var appendStarted = _timeProvider.GetTimestamp();
        var offset = 0;
        foreach (var batch in batches)
        {
            foreach (var record in batch)
            {
                record.FileName.CopyTo(characters.AsSpan(offset));
                offset += record.FileName.Length;
            }
        }
        result[4] = _timeProvider.GetElapsedTime(appendStarted).TotalMilliseconds;
        GC.KeepAlive(characters);
        return result;
    }

    static MftParsedSlice[] PackWriteSlices(WriteWorkload workload)
    {
        if (workload.LinkRowCount == 0)
        {
            return [.. workload.EntryBatches.Select(MftParsedSlice.Pack)];
        }

        var slices = new List<MftParsedSlice>(
            workload.EntryBatches.Length + workload.BaseLinkBatches.Length + workload.ExtensionLinkBatches.Length + 1);
        slices.AddRange(workload.EntryBatches.Select(MftParsedSlice.Pack));
        slices.AddRange(workload.BaseLinkBatches.Select(MftParsedSlice.PackLinks));
        slices.Add(MftParsedSlice.ForExtensionDataSizes([]));
        slices.AddRange(workload.ExtensionLinkBatches.Select(MftParsedSlice.PackLinks));
        return [.. slices];
    }

    static BlockFile CreateWriteBlock(string directory, WriteWorkload workload) => BlockFile.Create(new BlockFileCreateOptions
    {
        Path = Path.Combine(directory, "write.mlix"),
        Root = new VolumeKey('T'),
        VolumeSerial = 0,
        ProducerKind = ProducerKind.Mft,
        RootRow = 5,
        SlotCapacity = workload.Records,
        NameEntryCapacity = workload.ExpectedNameEntries,
        NamePoolCapacity = checked((workload.UniqueNames * 20) + ((workload.ExpectedNameEntries - workload.UniqueNames) * 16)),
        DeltaCapacity = workload.Records,
        LinkCapacity = workload.LinkRowCount,
        DeleteOnClose = true
    });

    static WriteWorkload CreateWriteWorkload(uint records, uint uniqueNames, SyntheticLinkOptions linkOptions)
    {
        var names = new string[uniqueNames];
        for (uint index = 0; index < uniqueNames; index++)
        {
            names[index] = string.Create(CultureInfo.InvariantCulture, $"file-{index:D11}.dat");
        }

        var baseLinks = new List<MftSyntheticLink>();
        var extensionLinks = new List<MftSyntheticLink>();
        var batches = new IReadOnlyList<MftRecord>[(records + 4095) / 4096];
        uint fileOrdinal = 0;
        for (uint start = 0; start < records; start += 4096)
        {
            var batch = new MftRecord[Math.Min(4096, records - start)];
            for (uint offset = 0; offset < batch.Length; offset++)
            {
                var row = start + offset;
                if (linkOptions.HasLinks && row == 5)
                {
                    batch[offset] = new MftRecord(5, 5,
                        new MftRecordFields(3, FileAttributes.Directory, sequenceNumber: 1), names[5 % uniqueNames]);
                    continue;
                }

                batch[offset] = new MftRecord(row, 5, new MftRecordFields(1, sequenceNumber: 1), names[row % uniqueNames]);
                if (!linkOptions.SelectsFile(fileOrdinal++))
                {
                    continue;
                }

                for (uint extra = 1; extra <= linkOptions.ExtraNamesPerLinkedFile; extra++)
                {
                    var link = new MftSyntheticLink(row, 1, 5, 1, SyntheticLinkOptions.LinkName(extra));
                    (extra <= 2 ? baseLinks : extensionLinks).Add(link);
                }
            }
            batches[start / 4096] = batch;
        }

        var linkRowCount = checked((uint)(baseLinks.Count + extensionLinks.Count));
        var extraDistinctNames = linkRowCount > 0 ? linkOptions.ExtraNamesPerLinkedFile : 0u;
        var liveFiles = linkOptions.HasLinks ? records - 1 : records;
        return new WriteWorkload(records, uniqueNames, batches,
            [.. baseLinks.Chunk(4096)], [.. extensionLinks.Chunk(4096)],
            linkRowCount, checked(records + linkRowCount), liveFiles, checked(uniqueNames + extraDistinctNames));
    }

    static bool TryParseWriteArguments(string[] arguments, out uint records, out int iterations, out uint uniqueNames,
        out SyntheticLinkOptions linkOptions)
    {
        records = 0;
        iterations = 0;
        uniqueNames = 0;
        linkOptions = default;
        if (arguments.Length < 6 || arguments[0] != "--synthetic" || arguments[2] != "--iterations" ||
            arguments[4] != "--unique-names" ||
            !uint.TryParse(arguments[1], CultureInfo.InvariantCulture, out records) || records is < 6 or > 20_000_000 ||
            !TryParseIterationsValue(arguments[3], out iterations, maximum: 100) ||
            !uint.TryParse(arguments[5], CultureInfo.InvariantCulture, out uniqueNames) ||
            uniqueNames < 1 || uniqueNames > records)
        {
            return false;
        }

        var tail = arguments.AsSpan(6);
        return !tail.Contains("--iterations") &&
               TryReadOptionPairs(tail, StringComparison.Ordinal, iterations, out _, out var options) &&
               SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: false, out linkOptions) &&
               options.Count == 0;
    }
}
