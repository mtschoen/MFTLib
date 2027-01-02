using System.Globalization;
using MFTLib;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    DateTime? _completionTimeOverride;
    async Task<int> RunIndexStorageAsync(string[] arguments)
    {
        if (!TryParseIndexStorageArguments(arguments, out var records, out var linkOptions, out var delivery))
        {
            await _output.WriteLineAsync(
                "Usage: Benchmark.exe index-storage --synthetic N [--linked-file-share S --extra-names M] [--delivery direct|dump|broker]");
            return 1;
        }

        var directory = Directory.CreateTempSubdirectory("mftlib-index-storage-");
        try
        {
            LogSystemInfo(_output.WriteLine);
            await _output.WriteLineAsync($"Input records: {records}");
            await _output.WriteLineAsync($"Delivery: {delivery}{(delivery == "broker" ? " (in-memory managed writer and frame codec)" : " (managed writer)")}");
            await _output.WriteLineAsync("Names: seed 42; random 20-character ASCII; 10% directories; .git and HEAD once per 100 records; root at 5");
            await _output.WriteLineAsync("Timing: managed input generation and production row writes; excludes block allocation; not native volume parsing");
            var (block, timings) = ProduceStorageBlock(records, linkOptions, directory.FullName, delivery);
            using (block)
            {
                if (timings.SkippedRecordCount != 0 || block.Header.IsCapacityExhausted)
                {
                    throw new InvalidOperationException("The synthetic input did not fit its planned block.");
                }

                WriteStorageReport(block, timings);
            }

            if (delivery == "direct")
            {
                await _output.WriteLineAsync($"Zero-link block byte-identical: {(linkOptions.HasLinks ? "not applicable" : ZeroLinkBlocksMatch(records, directory.FullName) ? "yes" : "no")}");
            }

            var memory = await _measureMemory(new ScenarioMemoryRequest("index-storage", "synthetic", 1,
                Rows: records, Links: linkOptions, Delivery: delivery)).ConfigureAwait(false);
            await _output.WriteLineAsync($"Peak private bytes: {memory.PeakPrivateBytes}");
            await _output.WriteLineAsync($"Peak working set bytes: {memory.PeakWorkingSetBytes}");
            await _output.WriteLineAsync($"Memory measurement: {memory.Method}; fresh process including input generation and block production");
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
        string directoryPath, string delivery = "direct", bool deleteOnClose = true, string fileName = "T-0000000000000000.mlix")
    {
        var geometry = new NtfsVolumeInformation(records * 1024L, 1024);
        var identity = new BlockContentIdentity(default, ScanShape.ForMft(includeFreed: false));
        var location = new MftBlockCapacity.FileLocation(new VolumeKey('T'),
            Path.Combine(directoryPath, fileName), 0, deleteOnClose);
        var request = new MftBlockProduceRequest
        {
            Volume = location.Volume,
            VolumeSerial = location.VolumeSerial,
            BlockPath = location.Path,
            DeleteOnClose = deleteOnClose,
            CacheTag = identity.CacheTag,
            ScanShape = identity.ScanShape
        };
        var timings = new StorageTimings { Delivery = delivery };
        var peakFileBytes = 0L;
        var block = MftBlockGrowth.ProduceUntilFit(request, attempt =>
        {
            // aislop-ignore-next-line dotnet/IDISP001 -- ProduceUntilFit owns each attempt and returns the retained block
            var attemptBlock = BlockFile.Create(MftBlockCapacity.CreateOptions(geometry, location, identity,
                attempt.MinimumCapacities));
            var writer = new BlockWriter(attemptBlock);
            timings.BaseMilliseconds = 0;
            timings.CountMilliseconds = 0;
            timings.ExtensionMilliseconds = 0;
            timings.LinkWriteMilliseconds = 0;
            var totalStarted = _timeProvider.GetTimestamp();
            using var source = new StorageSliceSource(records, linkOptions, delivery == "dump" ? MftRowValidation.Dump : MftRowValidation.None);
            var scanOptions = new MftScanOptions();
            var baseStarted = _timeProvider.GetTimestamp();
            var result = MftBlockRowWriter.WriteRows(writer, source, scanOptions, null, rows =>
                FinishStorageRows(attemptBlock, writer, rows, delivery, ref timings), CancellationToken.None);
            timings.BaseMilliseconds = _timeProvider.GetElapsedTime(baseStarted).TotalMilliseconds -
                                       timings.CountMilliseconds - timings.ExtensionMilliseconds - timings.LinkWriteMilliseconds;
            var completeStarted = _timeProvider.GetTimestamp();
            writer.Complete(_completionTimeOverride ?? _timeProvider.GetUtcNow().UtcDateTime, null);
            timings.CompleteMilliseconds = _timeProvider.GetElapsedTime(completeStarted).TotalMilliseconds;
            timings.TotalMilliseconds = _timeProvider.GetElapsedTime(totalStarted).TotalMilliseconds;
            timings.SkippedRecordCount = MftBlockScan.SaturateSkippedRecordCount(result.SkippedRecordCount);
            peakFileBytes = Math.Max(peakFileBytes, attemptBlock.Length);
            return new MftBlockProduceResult(attemptBlock, timings.SkippedRecordCount);
        }).Block;
        var buildStarted = _timeProvider.GetTimestamp();
        PostingBuilder.Build(block, null, CancellationToken.None);
        timings.RebuildMilliseconds = _timeProvider.GetElapsedTime(buildStarted).TotalMilliseconds;
        timings.PeakFileBytes = peakFileBytes;
        return (block, timings);
    }

    BlockWriteResult FinishStorageRows(BlockFile block, BlockWriter writer, MftBlockRowWrite rows,
        string delivery, ref StorageTimings timings)
    {
        var started = _timeProvider.GetTimestamp();
        if (delivery == "broker" && !RequiresBrokerLinkFrames(writer.NameRegionsNeedGrowth))
        {
            return FinishBrokerRows(block, writer, rows, 0, ref timings);
        }
        var accepted = rows.Links.Preflight();
        timings.CountMilliseconds += _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        var capacity = LinkLayout.PlanScanCapacity(accepted, block.SlotCapacity);
        if (delivery == "broker")
        {
            return FinishBrokerRows(block, writer, rows, capacity, ref timings);
        }

        started = _timeProvider.GetTimestamp();
        block.ExtendLinkCapacity(capacity);
        timings.ExtensionMilliseconds += _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        started = _timeProvider.GetTimestamp();
        rows.Links.Write(MftBlockLinkSink.Instance);
        timings.LinkWriteMilliseconds += _timeProvider.GetElapsedTime(started).TotalMilliseconds;
        return StorageResult(writer, rows);
    }

    internal static bool RequiresBrokerLinkFrames(bool nameRegionsNeedGrowth) => !nameRegionsNeedGrowth;

    BlockWriteResult FinishBrokerRows(BlockFile block, BlockWriter writer, MftBlockRowWrite rows,
        uint capacity, ref StorageTimings timings)
    {
        var frames = new MemoryBrokerFrames();
        if (writer.NameRegionsNeedGrowth)
        {
            frames.Capacity(0);
        }
        else
        {
            var hostStarted = _timeProvider.GetTimestamp();
            frames.Capacity(capacity);
            var batching = new BrokerBatchingSink(frames);
            rows.Links.Write(batching);
            batching.Flush();
            timings.LinkWriteMilliseconds += _timeProvider.GetElapsedTime(hostStarted).TotalMilliseconds;
        }

        var offset = 0;
        while (frames.TryRead(ref offset, out var frame))
        {
            if (frame is LinkCapacityFrame linkCapacity)
            {
                var clientStarted = _timeProvider.GetTimestamp();
                block.ExtendLinkCapacity(linkCapacity.Capacity);
                timings.ExtensionMilliseconds += _timeProvider.GetElapsedTime(clientStarted).TotalMilliseconds;
                continue;
            }

            if (frame is not LinkBatchFrame batch)
            {
                continue;
            }

            var batchStarted = _timeProvider.GetTimestamp();
            using var access = block.TakeAccess();
            foreach (var (link, name) in batch.Links.Zip(batch.Names))
            {
                var refusal = MftBlockLinkSink.Instance.TryAddLink(writer, access, in link, name);
                if (refusal != WriteRefusal.None)
                {
                    throw new InvalidOperationException($"The in-memory broker client refused a link: {refusal}.");
                }
            }
            timings.LinkWriteMilliseconds += _timeProvider.GetElapsedTime(batchStarted).TotalMilliseconds;
        }
        timings.FrameBytes = frames.Bytes.Length;
        timings.StreamDecodePasses = 1;
        return StorageResult(writer, rows);
    }

    static BlockWriteResult StorageResult(BlockWriter writer, MftBlockRowWrite rows) =>
        new(writer.RowCount, writer.Block.NamePoolUsed,
            rows.BaseWrite.SkippedRecordCount + rows.Links.SkippedCount + rows.Links.WriteSkippedCount);

    bool ZeroLinkBlocksMatch(uint records, string directory)
    {
        const string firstName = "zero-first.mlix";
        _completionTimeOverride = DateTime.UnixEpoch;
        const string secondName = "zero-second.mlix";
        ProduceStorageBlock(records, default, directory, fileName: firstName, deleteOnClose: false).Block.Dispose();
        ProduceStorageBlock(records, default, directory, fileName: secondName, deleteOnClose: false).Block.Dispose();
        _completionTimeOverride = null;
        return File.ReadAllBytes(Path.Combine(directory, firstName)).AsSpan()
            .SequenceEqual(File.ReadAllBytes(Path.Combine(directory, secondName)));
    }

    void WriteStorageReport(BlockFile block, StorageTimings timings)
    {
        var (liveRows, liveFiles) = BlockHeader.ReadLiveCounts(in block.Header);
        WriteTime("Base slice time", timings.BaseMilliseconds);
        WriteTime("Link count time", timings.CountMilliseconds);
        WriteTime("Link extension time", timings.ExtensionMilliseconds);
        WriteTime("Link write time", timings.LinkWriteMilliseconds);
        WriteTime("Total managed-writer time", timings.TotalMilliseconds);
        var scanWriteMilliseconds = timings.BaseMilliseconds + timings.CountMilliseconds +
                                    timings.ExtensionMilliseconds + timings.LinkWriteMilliseconds;
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Scan write time: {scanWriteMilliseconds:F3} ms"));
        _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(scanWriteMilliseconds, liveRows,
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
        WriteTime("Complete time (posting build, flag and flush)", timings.CompleteMilliseconds);
        _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(timings.CompleteMilliseconds, liveRows,
            "Complete time per row", indent: false));
        WriteTime("Posting build time", timings.RebuildMilliseconds);
        _output.WriteLine(SyntheticLinkOptions.FormatTimePerRow(timings.RebuildMilliseconds, liveRows,
            "Posting build time per row", indent: false));
        _output.WriteLine($"Posting base names: {block.PostingBaseNameCount}");
        _output.WriteLine($"Posting base rows: {block.PostingBaseRowCount}");
        _output.WriteLine($"Posting offset bytes: {BlockLayout.PostingOffsetRegionBytes(block.NameEntryCapacity)}");
        _output.WriteLine($"Posting row words: {block.SlotCapacity + block.LinkCapacity}");
        _output.WriteLine($"Posting row bytes: {BlockLayout.PostingRowRegionBytes(block.SlotCapacity, block.LinkCapacity)}");
        _output.WriteLine($"Delta capacity: {block.DeltaCapacity}");
        _output.WriteLine($"Delta head bytes: {BlockLayout.DeltaHeadRegionBytes(block.NameEntryCapacity)}");
        _output.WriteLine($"Delta entry bytes: {BlockLayout.DeltaEntryRegionBytes(block.DeltaCapacity)}");
        _output.WriteLine($"Final file bytes: {block.Length}");
        _output.WriteLine($"Peak file bytes: {timings.PeakFileBytes}");
        var reserve = (uint)Math.Min((block.SlotCapacity + 4UL) / 5UL,
            LinkLayout.LargestCapacityBeside(block.SlotCapacity));
        var derivedBytes = BlockLayout.TotalBlockBytes(block.SlotCapacity, block.NameEntryCapacity, block.DeltaCapacity,
            block.NamePoolCapacity, reserve);
        _output.WriteLine($"Derived former-reserve link capacity: {reserve}");
        _output.WriteLine($"Derived former-reserve file bytes: {derivedBytes}");
        _output.WriteLine($"Derived exact-minus-former file bytes: {block.Length - derivedBytes}");
        if (timings.Delivery == "broker")
        {
            _output.WriteLine($"Broker frame bytes: {timings.FrameBytes}");
            _output.WriteLine($"Broker stream decode passes: {timings.StreamDecodePasses}");
            _output.WriteLine(timings.LinkWriteMilliseconds > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Broker throughput bytes per second: {timings.FrameBytes * 1000.0 / timings.LinkWriteMilliseconds:F0}")
                : "Broker throughput bytes per second: unavailable (zero measured interval)");
        }
    }

    void WriteTime(string label, double milliseconds) =>
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{label}: {milliseconds:F3} ms"));


    struct StorageTimings
    {
        public string Delivery;
        public double BaseMilliseconds;
        public double CountMilliseconds;
        public double ExtensionMilliseconds;
        public double LinkWriteMilliseconds;
        public double CompleteMilliseconds;
        public double RebuildMilliseconds;
        public double TotalMilliseconds;
        public long PeakFileBytes;
        public long FrameBytes;
        public uint SkippedRecordCount;
        public int StreamDecodePasses;
    }

    static bool TryParseIndexStorageArguments(string[] arguments, out uint records, out SyntheticLinkOptions linkOptions,
        out string delivery)
    {
        records = 0;
        linkOptions = default;
        delivery = "direct";
        if (arguments.Length < 2 || !arguments[0].Equals("--synthetic", StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(arguments[1], CultureInfo.InvariantCulture, out records) || records is < 6 or > 100_000_000)
        {
            return false;
        }

        var tail = arguments.AsSpan(2);
        if (tail.Contains("--iterations", StringComparer.OrdinalIgnoreCase) ||
            !TryReadOptionPairs(tail, StringComparison.OrdinalIgnoreCase, 1, out _, out var options))
        {
            return false;
        }
        if (options.Remove("--delivery", out var selected))
        {
            delivery = selected.ToLowerInvariant();
        }
        return delivery is "direct" or "dump" or "broker" &&
               SyntheticLinkOptions.TryTakeLinkOptions(options, allowSeed: false, out linkOptions) &&
               options.Count == 0;
    }

    sealed class StorageSliceSource(uint records, SyntheticLinkOptions linkOptions, MftRowValidation validation = MftRowValidation.None) : IMftSliceSource
    {
        public MftRowValidation Validation => validation;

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
