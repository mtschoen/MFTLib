using System.Globalization;
using MFTLib;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    async Task<int> RunIndexStorageAsync(string[] arguments)
    {
        if (!TryParseIndexStorageArguments(arguments, out var records, out var linkOptions))
        {
            await _output.WriteLineAsync(
                "Usage: Benchmark.exe index-storage --synthetic N [--linked-file-share S --extra-names M]").ConfigureAwait(false);
            return 1;
        }

        var directory = Directory.CreateTempSubdirectory("mftlib-index-storage-");
        try
        {
            LogSystemInfo(_output.WriteLine);
            await _output.WriteLineAsync($"Input records: {records}");
            await _output.WriteLineAsync("Names: seed 42; random 20-character ASCII; 10% directories; .git and HEAD once per 100 records; root at 5");
            await _output.WriteLineAsync("Timing: managed input generation and production row writes; excludes block allocation and completion");
            var (block, timings) = ProduceStorageBlock(records, linkOptions, directory.FullName);
            using (block)
            {
                if (timings.SkippedRecordCount != 0 || block.Header.IsCapacityExhausted)
                {
                    throw new InvalidOperationException("The synthetic input did not fit its planned block.");
                }

                WriteStorageReport(block, timings);
            }

            return 0;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
        {
            await _output.WriteLineAsync($"Error: {exception.Message}").ConfigureAwait(false);
            return 1;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    (BlockFile Block, StorageTimings Timings) ProduceStorageBlock(uint records, SyntheticLinkOptions linkOptions,
        string directoryPath)
    {
        var geometry = new NtfsVolumeInformation(records * 1024L, 1024);
        var identity = new BlockContentIdentity(default, ScanShape.ForMft(includeFreed: false));
        var location = new MftBlockCapacity.FileLocation(new VolumeKey('T'),
            Path.Combine(directoryPath, "T-0000000000000000.mlix"), 0, DeleteOnClose: true);
        var request = new MftBlockProduceRequest
        {
            Volume = location.Volume,
            VolumeSerial = location.VolumeSerial,
            BlockPath = location.Path,
            DeleteOnClose = true,
            CacheTag = identity.CacheTag,
            ScanShape = identity.ScanShape
        };
        var elapsed = 0.0;
        var skippedRecordCount = 0u;
        var completeMilliseconds = 0.0;
        // The scan reruns into a larger block when the planned regions run out, as every producer does.
        var block = MftBlockGrowth.ProduceUntilFit(request, attempt =>
        {
            // aislop-ignore-next-line dotnet/IDISP001 -- the produce result owns the block and ProduceUntilFit returns or disposes it
            var attemptBlock = BlockFile.Create(MftBlockCapacity.CreateOptions(geometry, location, identity,
                attempt.MinimumCapacities));
            var writer = new BlockWriter(attemptBlock);
            var started = _timeProvider.GetTimestamp();
            using var source = new StorageSliceSource(records, linkOptions);
            var attemptResult = MftBlockRowWriter.Write(writer, source, new MftScanOptions(), null, CancellationToken.None);
            elapsed = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            var completeStarted = _timeProvider.GetTimestamp();
            writer.Complete(DateTime.UtcNow, null);
            completeMilliseconds = _timeProvider.GetElapsedTime(completeStarted).TotalMilliseconds;
            skippedRecordCount = MftBlockScan.SaturateSkippedRecordCount(attemptResult.SkippedRecordCount);
            return new MftBlockProduceResult(attemptBlock, skippedRecordCount);
        }).Block;
        var buildStarted = _timeProvider.GetTimestamp();
        PostingBuilder.Build(block, null, CancellationToken.None);
        var buildMilliseconds = _timeProvider.GetElapsedTime(buildStarted).TotalMilliseconds;
        return (block, new StorageTimings(elapsed, completeMilliseconds, buildMilliseconds, skippedRecordCount));
    }

    void WriteStorageReport(BlockFile block, StorageTimings timings)
    {
        var (liveRows, liveFiles) = BlockHeader.ReadLiveCounts(in block.Header);
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Scan write time: {timings.ScanMilliseconds:F3} ms"));
        _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(timings.ScanMilliseconds, liveRows,
            "Scan write time per row", indent: false));
        _output.WriteLine($"Live rows: {liveRows}");
        _output.WriteLine($"Live files: {liveFiles}");
        _output.WriteLine($"Link rows: {block.LinkRowCount}");
        _output.WriteLine($"Link capacity: {block.LinkCapacity}");
        _output.WriteLine($"Skipped records: {timings.SkippedRecordCount}");
        _output.WriteLine($"Slot capacity: {block.SlotCapacity}");
        _output.WriteLine($"Name entry capacity: {block.NameEntryCapacity}");
        _output.WriteLine($"Name entries: {block.NameEntryCount}");
        _output.WriteLine($"Name-pool used bytes: {block.NamePoolUsed}");
        _output.WriteLine($"Name-pool capacity bytes: {block.NamePoolCapacity}");
        _output.WriteLine($"Name-entry used bytes: {(long)block.NameEntryCount * NameEntry.Bytes}");
        _output.WriteLine($"Name-entry reserved bytes: {BlockLayout.NameEntryRegionBytes(block.NameEntryCapacity)}");
        _output.WriteLine($"Bucket bytes: {BlockLayout.BucketRegionBytes(block.NameEntryCapacity)}");
        _output.WriteLine($"Link row bytes: {LinkLayout.RowRegionBytes(block.LinkCapacity)}");
        _output.WriteLine($"Link entry bytes: {LinkLayout.EntryRegionBytes(block.LinkCapacity)}");
        _output.WriteLine($"Link bucket bytes: {LinkLayout.BucketRegionBytes(block.LinkCapacity)}");
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Complete time (posting build, flag and flush): {timings.CompleteMilliseconds:F3} ms"));
        _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(timings.CompleteMilliseconds, liveRows,
            "Complete time per row", indent: false));
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"Posting build time (rebuild over the resident block): {timings.BuildMilliseconds:F3} ms"));
        _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(timings.BuildMilliseconds, liveRows,
            "Posting build time per row", indent: false));
        _output.WriteLine($"Posting base names: {block.PostingBaseNameCount}");
        _output.WriteLine($"Posting base rows: {block.PostingBaseRowCount}");
        _output.WriteLine($"Posting offset bytes: {BlockLayout.PostingOffsetRegionBytes(block.NameEntryCapacity)}");
        _output.WriteLine($"Posting row bytes: {BlockLayout.PostingRowRegionBytes(block.SlotCapacity, block.LinkCapacity)}");
        _output.WriteLine($"Delta capacity: {block.DeltaCapacity}");
        _output.WriteLine($"Delta head bytes: {BlockLayout.DeltaHeadRegionBytes(block.NameEntryCapacity)}");
        _output.WriteLine($"Delta entry bytes: {BlockLayout.DeltaEntryRegionBytes(block.DeltaCapacity)}");
        _output.WriteLine($"File bytes: {block.Length}");
    }

    readonly record struct StorageTimings(double ScanMilliseconds, double CompleteMilliseconds, double BuildMilliseconds, uint SkippedRecordCount);

    static bool TryParseIndexStorageArguments(string[] arguments, out uint records, out SyntheticLinkOptions linkOptions)
    {
        records = 0;
        linkOptions = default;
        if (arguments.Length < 2 || !arguments[0].Equals("--synthetic", StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(arguments[1], CultureInfo.InvariantCulture, out records) || records is < 6 or > 100_000_000)
        {
            return false;
        }

        var tail = arguments.AsSpan(2);
        return !tail.Contains("--iterations", StringComparer.OrdinalIgnoreCase) &&
               TryReadOptionPairs(tail, StringComparison.OrdinalIgnoreCase, 1, out _, out var options) &&
               SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: false, out linkOptions) &&
               options.Count == 0;
    }

    sealed class StorageSliceSource(uint records, SyntheticLinkOptions linkOptions) : IMftSliceSource
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices()
        {
            var baseLinks = new List<MftSyntheticLink>();
            var extensionLinks = new List<MftSyntheticLink>();
            uint fileOrdinal = 0;
            foreach (var batch in StorageBatches(records))
            {
                yield return MftParsedSlice.Pack(batch);
                if (!linkOptions.HasLinks)
                {
                    continue;
                }

                foreach (var record in batch)
                {
                    if (record.IsDirectory || !linkOptions.SelectsFile(fileOrdinal++))
                    {
                        continue;
                    }

                    for (uint extra = 1; extra <= linkOptions.ExtraNamesPerLinkedFile; extra++)
                    {
                        var link = new MftSyntheticLink(record.RecordNumber, record.SequenceNumber, 5, 1,
                            SyntheticLinkOptions.LinkName(extra));
                        (extra <= 2 ? baseLinks : extensionLinks).Add(link);
                    }
                }
            }

            if (!linkOptions.HasLinks)
            {
                yield break;
            }

            foreach (var chunk in baseLinks.Chunk(4096))
            {
                yield return MftParsedSlice.PackLinks(chunk);
            }

            yield return MftParsedSlice.ForExtensionDataSizes([]);
            foreach (var chunk in extensionLinks.Chunk(4096))
            {
                yield return MftParsedSlice.PackLinks(chunk);
            }
        }

        public MftSliceCompletion Finish() => new(0, []);

        public void Dispose()
        {
        }
    }

    static IEnumerable<IReadOnlyList<MftRecord>> StorageBatches(uint records)
    {
        var random = new Random(42);
        const int batchSize = 4096;
        for (uint start = 0; start < records;)
        {
            var batch = new MftRecord[(int)Math.Min(batchSize, records - start)];
            foreach (ref var record in batch.AsSpan())
            {
                var row = start++;
                var name = row == 5 ? "." : (row % 100) switch
                {
                    0 => ".git",
                    1 => "HEAD",
                    _ => string.Create(20, random, static (characters, generator) =>
                    {
                        foreach (ref var character in characters)
                        {
                            character = (char)generator.Next('a', 'z' + 1);
                        }
                    })
                };
                var directory = row == 5 || row % 10 == 0;
                record = new MftRecord(row, 5, new MftRecordFields((ushort)(directory ? 3 : 1), sequenceNumber: 1), name);
            }
            yield return batch;
        }
    }
}
