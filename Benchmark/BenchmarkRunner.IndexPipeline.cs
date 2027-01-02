using System.Globalization;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    async Task<int> RunIndexPipelineAsync(string[] arguments)
    {
        if (!TryParsePipelineArguments(arguments, out var rows, out var distinctNames, out var iterations,
                out var linkOptions))
        {
            await _output.WriteLineAsync(
                "Usage: Benchmark.exe index-pipeline --synthetic N [--distinct-names N] [--linked-file-share S --extra-names M] [--iterations K]");
            return 1;
        }

        var directory = Directory.CreateTempSubdirectory("mftlib-index-pipeline-");
        try
        {
            LogSystemInfo(_output.WriteLine);
            await _output.WriteLineAsync($"Rows: {rows}; Distinct names: {distinctNames}; Iterations: {iterations}");
            await _output.WriteLineAsync("ASCII names, sequential slots; after the vocabulary is written, names use a multiplicative permutation.");
            await _output.WriteLineAsync("One fresh-block warmup, then fresh blocks; completion includes posting construction and flush.");
            await _output.WriteLineAsync("Row passes warm their pages once; name pass consumes every character. Allocation and disposal are not timed.");
            var sizing = ProduceStorageBlock(rows, linkOptions, directory.FullName);
            {
                WriteStorageReport(sizing.Block, sizing.Timings);
                sizing.Block.Dispose();
            }
            double[][] samples =
            [
                new double[iterations], new double[iterations], new double[iterations],
                new double[iterations], new double[iterations]
            ];

            long metadataChecksum = 0;
            long nameChecksum = 0;
            ulong liveRowCount = rows;
            ulong onePerFileRows = rows;
            await using var capture = new ScenarioMemoryCapture();
            for (var iteration = -1; iteration < iterations; iteration++)
            {
                using var block = PopulatePipelineBlock(directory.FullName, rows, distinctNames, linkOptions,
                    out var writer);
                var started = _timeProvider.GetTimestamp();
                writer.Complete(DateTime.UnixEpoch, null);
                RecordPipelineSample(samples[0], iteration, started);
                liveRowCount = block.Header.LiveRowCount;
                started = _timeProvider.GetTimestamp();
                using (block.TakeAccess())
                {
                    PostingBuilder.Build(block, null, CancellationToken.None);
                }
                RecordPipelineSample(samples[1], iteration, started);

                var root = new RootBlock(new VolumeKey('T'), block);
                ReadPipelineRows(root, readNames: false, oneRowPerFile: false, out _);
                ReadPipelineRows(root, readNames: true, oneRowPerFile: false, out _);
                ReadPipelineRows(root, readNames: true, oneRowPerFile: true, out _);
                started = _timeProvider.GetTimestamp();
                metadataChecksum = ReadPipelineRows(root, readNames: false, oneRowPerFile: false, out _);
                RecordPipelineSample(samples[2], iteration, started);
                started = _timeProvider.GetTimestamp();
                nameChecksum = ReadPipelineRows(root, readNames: true, oneRowPerFile: false, out _);
                RecordPipelineSample(samples[3], iteration, started);
                started = _timeProvider.GetTimestamp();
                ReadPipelineRows(root, readNames: true, oneRowPerFile: true, out onePerFileRows);
                RecordPipelineSample(samples[4], iteration, started);
                capture.Sample();
            }

            string[] labels = ["block-completion", "posting-rebuild", "rows-metadata", "rows-names", "rows-one-per-file"];
            ulong[] rowDenominators = [liveRowCount, liveRowCount, liveRowCount, liveRowCount, onePerFileRows];
            foreach (var ((label, timings), denominator) in labels.Zip(samples).Zip(rowDenominators))
            {
                await _output.WriteLineAsync($"--- {label} ---");
                var median = Median(timings);
                await _output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"  Median: {median:F3} ms"));
                await _output.WriteLineAsync(SyntheticLinkOptions.FormatTimePerRow(median, denominator));
            }
            await _output.WriteLineAsync($"Metadata Checksum: {metadataChecksum}; Name Checksum: {nameChecksum}");
            RunPipelinePaths(directory.FullName, rows, iterations);
            await _output.WriteLineAsync("Memory scope: whole pipeline, including synthetic input generation, warmup and all iterations; not per-scenario.");
            PrintMemory(await capture.FinishAsync().ConfigureAwait(false), _output.WriteLine);
            return 0;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    static BlockFile PopulatePipelineBlock(string directory, uint rows, uint distinctNames,
        SyntheticLinkOptions linkOptions, out BlockWriter writer)
    {
        if (!linkOptions.HasLinks)
        {
            // aislop-ignore-next-line dotnet/IDISP001 -- caller owns and disposes the returned BlockFile
            var walkBlock = CreatePipelineBlock(directory, rows, distinctNames);
            writer = new BlockWriter(walkBlock);
            for (uint row = 0; row < rows; row++)
            {
                var identifier = row < distinctNames ? row : (uint)((ulong)row * 2654435761 % distinctNames);
                var name = string.Create(CultureInfo.InvariantCulture, $"file-{identifier:D8}");
                if (writer.TryWriteRow(row, name, new RowColumns(0, RowFlags.InUse, 0, 1, 0, 0)) != WriteRefusal.None)
                {
                    walkBlock.Dispose();
                    throw new InvalidOperationException("Synthetic pipeline input did not fit its block.");
                }
            }

            return walkBlock;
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
        var extraNames = linkOptions.ExtraNamesPerLinkedFile;
        // aislop-ignore-next-line dotnet/IDISP001 -- caller owns and disposes the returned BlockFile
        var mftBlock = BlockFile.Create(new BlockFileCreateOptions
        {
            Path = Path.Combine(directory, "T-0000000000000000.mlix"),
            Root = new VolumeKey('T'),
            VolumeSerial = 0,
            ProducerKind = ProducerKind.Mft,
            RootRow = 5,
            SlotCapacity = rows + 5,
            NameEntryCapacity = checked(distinctNames + extraNames + 1),
            NamePoolCapacity = checked((distinctNames * 13) + (extraNames * 16) + 16),
            DeltaCapacity = BlockLayout.ComputeDeltaCapacity(rows + 5),
            LinkCapacity = linkRows,
            DeleteOnClose = true
        });
        writer = new BlockWriter(mftBlock);
        writer.TryWriteRow(5, ".", new RowColumns(5, RowFlags.InUse | RowFlags.Directory, 0, 0, 0, 1));
        for (uint ordinal = 0; ordinal + 1 < rows; ordinal++)
        {
            var record = 6 + ordinal;
            var identifier = ordinal < distinctNames ? ordinal : (uint)((ulong)ordinal * 2654435761 % distinctNames);
            var name = string.Create(CultureInfo.InvariantCulture, $"file-{identifier:D8}");
            var columns = new RowColumns(5, RowFlags.InUse, 0, 1, 0, 1);
            if (writer.TryWriteRow(record, name, in columns) != WriteRefusal.None)
            {
                mftBlock.Dispose();
                throw new InvalidOperationException("Synthetic pipeline input did not fit its block.");
            }

            if (!linkOptions.SelectsFile(ordinal))
            {
                continue;
            }

            for (uint extra = 1; extra <= extraNames; extra++)
            {
                if (writer.TryAddLinkRow(record, SyntheticLinkOptions.LinkName(extra), in columns, out _) !=
                    WriteRefusal.None)
                {
                    mftBlock.Dispose();
                    throw new InvalidOperationException("Synthetic pipeline link input did not fit its block.");
                }
            }
        }

        return mftBlock;
    }

    static BlockFile CreatePipelineBlock(string directory, uint rows, uint distinctNames) => BlockFile.Create(new BlockFileCreateOptions
    {
        Path = Path.Combine(directory, "T-0000000000000000.mlix"),
        Root = new VolumeKey('T'),
        VolumeSerial = 0,
        ProducerKind = ProducerKind.Walk,
        SlotCapacity = rows,
        NameEntryCapacity = distinctNames,
        NamePoolCapacity = checked(distinctNames * 13),
        DeltaCapacity = BlockLayout.ComputeDeltaCapacity(rows),
        DeleteOnClose = true
    });

    void RecordPipelineSample(double[] samples, int iteration, long started)
    {
        var elapsed = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        if (iteration >= 0)
        {
            samples[iteration] = elapsed;
        }
    }

    static long ReadPipelineRows(RootBlock root, bool readNames, bool oneRowPerFile, out ulong visitedRows)
    {
        using var borrow = new SnapshotBorrow(root);
        var query = new SearchQuery(null) { OneRowPerFile = oneRowPerFile };
        using var enumerator = new IndexRowEnumerator(
            RowEnumerationResources.ForSingle(new QueryScope(borrow, CancellationToken.None), query), query);
        long checksum = 0;
        ulong count = 0;
        while (enumerator.MoveNext())
        {
            count++;
            var row = enumerator.Current;
            if (readNames)
            {
                var name = row.Name;
                // Consume every character, as the duplicate-name hash passes do, without allocating strings.
                foreach (var character in name)
                {
                    checksum = unchecked(checksum * 31 + character);
                }
            }
            else
            {
                checksum += row.Size;
            }
        }

        visitedRows = count;
        return checksum;
    }

    static bool TryParsePipelineArguments(string[] arguments, out uint rows, out uint distinctNames,
        out int iterations, out SyntheticLinkOptions linkOptions)
    {
        rows = 0;
        distinctNames = 0;
        iterations = 5;
        linkOptions = default;
        if (arguments.Length < 2 || arguments[0] != "--synthetic" ||
            !uint.TryParse(arguments[1], CultureInfo.InvariantCulture, out rows) || rows is 0 or > 100_000_000 ||
            !TryReadOptionPairs(arguments.AsSpan(2), StringComparison.Ordinal, defaultIterations: 5,
                out iterations, out var options))
        {
            return false;
        }

        distinctNames = rows;
        return TryTakeUIntOption(options, "--distinct-names", 1, rows, ref distinctNames) &&
               SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: false, out linkOptions) &&
               options.Count == 0;
    }
}
