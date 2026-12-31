using System.Globalization;
using MFTLib;
using MFTLib.Index;

namespace Benchmark;

/// <summary>
///     Builds a catch-up workload with optional initial hard links and real <see cref="UsnReason.HardLinkChange" />
///     adds and removes, tracking the expected final link rows for post-replay verification.
/// </summary>
internal sealed class CatchUpLinkPlan
{
    const int BatchSize = 512;
    const uint RootRow = 5;
    const uint FirstFileRow = 6;
    static readonly DateTime Timestamp = new(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);

    CatchUpLinkPlan()
    {
    }

    internal MftRecord[] BaseRecords { get; private init; } = [];
    internal MftSyntheticLink[] InitialLinks { get; private init; } = [];
    internal (UsnJournalEntry[] Entries, UsnJournalCursor Cursor)[] Batches { get; private init; } = [];
    IReadOnlyList<(uint Record, string Name)> ExpectedPresentLinks { get; init; } = [];
    IReadOnlyList<(uint Record, string Name)> ExpectedRemovedLinks { get; init; } = [];
    internal int HardLinkRecords { get; private init; }
    internal int LinkAdds { get; private init; }
    internal int LinkRemoves { get; private init; }
    internal uint InitialLiveRows { get; private init; }

    internal static CatchUpLinkPlan Build(int count, SyntheticLinkOptions linkOptions, double hardLinkShare)
    {
        var baseRecords = BenchmarkRunner.MakeCatchUpScan(count);
        var activeLinksByRecord = new Dictionary<uint, Queue<string>>();
        var removableRecords = new Queue<uint>();
        var initialLinks = SeedInitialLinks(count, linkOptions, activeLinksByRecord, removableRecords);
        var hardLinkOptions = new SyntheticLinkOptions(hardLinkShare, hardLinkShare > 0.0 ? 1u : 0u);
        var (entries, removedLinks, linkAdds, linkRemoves) = BuildJournalEntries(
            count, hardLinkOptions, activeLinksByRecord, removableRecords);

        var presentLinks = activeLinksByRecord
            .SelectMany(pair => pair.Value.Select(name => (pair.Key, name)))
            .ToList();
        var batches = entries.Chunk(BatchSize)
            .Select((batch, batchIndex) =>
            {
                var lastOffset = (batchIndex * BatchSize) + batch.Length;
                return (batch, BenchmarkRunner.CatchUpStart with
                {
                    NextUsn = BenchmarkRunner.CatchUpStart.NextUsn + lastOffset
                });
            })
            .ToArray();
        var initialLiveRows = checked((uint)(baseRecords.Length + initialLinks.Length));
        return new CatchUpLinkPlan
        {
            BaseRecords = baseRecords,
            InitialLinks = initialLinks,
            Batches = batches,
            ExpectedPresentLinks = presentLinks,
            ExpectedRemovedLinks = removedLinks,
            HardLinkRecords = linkAdds + linkRemoves,
            LinkAdds = linkAdds,
            LinkRemoves = linkRemoves,
            InitialLiveRows = initialLiveRows
        };
    }

    static MftSyntheticLink[] SeedInitialLinks(int count, SyntheticLinkOptions linkOptions,
        Dictionary<uint, Queue<string>> activeLinksByRecord, Queue<uint> removableRecords)
    {
        var initialLinks = new List<MftSyntheticLink>();
        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            if (!linkOptions.SelectsFile((uint)ordinal))
            {
                continue;
            }

            var recordNumber = FirstFileRow + (uint)ordinal;
            var active = new Queue<string>((int)linkOptions.ExtraNamesPerLinkedFile);
            for (uint extra = 1; extra <= linkOptions.ExtraNamesPerLinkedFile; extra++)
            {
                var name = SyntheticLinkOptions.LinkName(extra);
                initialLinks.Add(new MftSyntheticLink(recordNumber, 1, RootRow, 1, name));
                active.Enqueue(name);
                removableRecords.Enqueue(recordNumber);
            }

            activeLinksByRecord[recordNumber] = active;
        }

        return [.. initialLinks];
    }

    static (UsnJournalEntry[] Entries, List<(uint Record, string Name)> RemovedLinks, int LinkAdds, int LinkRemoves)
        BuildJournalEntries(int count, SyntheticLinkOptions hardLinkOptions,
            Dictionary<uint, Queue<string>> activeLinksByRecord, Queue<uint> removableRecords)
    {
        var entries = new UsnJournalEntry[count];
        var removedLinks = new List<(uint Record, string Name)>();
        var linkAdds = 0;
        var linkRemoves = 0;
        var nextToggleRemoves = removableRecords.Count > 0;

        for (var offset = 0; offset < count; offset++)
        {
            var usn = BenchmarkRunner.CatchUpStart.NextUsn + offset;
            if (!hardLinkOptions.SelectsFile((uint)offset))
            {
                var targetRecord = FirstFileRow + (uint)(offset % count);
                entries[offset] = MakeEntry(targetRecord, usn,
                    UsnReason.DataOverwrite | UsnReason.Close,
                    string.Create(CultureInfo.InvariantCulture, $"old-{offset % count + 1:D7}"));
                continue;
            }

            if (nextToggleRemoves && TryDequeueRemovableLink(removableRecords, activeLinksByRecord,
                    out var removeRecord, out var removeName))
            {
                entries[offset] = MakeEntry(removeRecord, usn, UsnReason.HardLinkChange | UsnReason.Close, removeName);
                removedLinks.Add((removeRecord, removeName));
                linkRemoves++;
                nextToggleRemoves = false;
                continue;
            }

            var addRecord = FirstFileRow + (uint)(offset % count);
            var addName = string.Create(CultureInfo.InvariantCulture, $"added-link-{offset:D7}.txt");
            entries[offset] = MakeEntry(addRecord, usn, UsnReason.HardLinkChange | UsnReason.Close, addName);
            if (!activeLinksByRecord.TryGetValue(addRecord, out var queue))
            {
                activeLinksByRecord[addRecord] = queue = new Queue<string>();
            }

            queue.Enqueue(addName);
            removableRecords.Enqueue(addRecord);
            linkAdds++;
            nextToggleRemoves = true;
        }

        return (entries, removedLinks, linkAdds, linkRemoves);
    }

    static bool TryDequeueRemovableLink(Queue<uint> removableRecords,
        Dictionary<uint, Queue<string>> activeLinksByRecord, out uint record, out string name)
    {
        while (removableRecords.TryDequeue(out record))
        {
            if (activeLinksByRecord.TryGetValue(record, out var links) && links.TryDequeue(out var found))
            {
                name = found;
                return true;
            }
        }

        record = 0;
        name = string.Empty;
        return false;
    }

    static UsnJournalEntry MakeEntry(uint recordNumber, long usn, UsnReason reason, string fileName) =>
        new(new UsnJournalEntryOptions
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = RootRow,
            SequenceNumber = 1,
            Usn = usn,
            TimestampUtc = Timestamp,
            Reason = reason,
            FileAttributes = FileAttributes.Archive,
            FileName = fileName
        });

    internal IVolumeScan OpenScan() => new LinkedSliceScan(BaseRecords, InitialLinks);

    internal void Verify(BlockFile block)
    {
        var writer = new BlockWriter(block);
        foreach (var (record, name) in ExpectedPresentLinks)
        {
            if (!writer.TryFindFileRow(record, RootRow, name, out _))
            {
                throw new InvalidOperationException($"Expected hard link '{name}' on record {record} after catch-up.");
            }
        }

        foreach (var (record, name) in ExpectedRemovedLinks)
        {
            if (writer.TryFindFileRow(record, RootRow, name, out _))
            {
                throw new InvalidOperationException($"Removed hard link '{name}' on record {record} survived catch-up.");
            }
        }
    }

    sealed class LinkedSliceScan(MftRecord[] baseRecords, MftSyntheticLink[] links) : IVolumeScan
    {
        public MftRowValidation Validation => MftRowValidation.None;

        public IEnumerable<MftParsedSlice> Slices()
        {
            foreach (var chunk in baseRecords.Chunk(4096))
            {
                yield return MftParsedSlice.Pack(chunk);
            }

            if (links.Length == 0)
            {
                yield break;
            }

            yield return MftParsedSlice.ForExtensionDataSizes([]);
            foreach (var chunk in links.Chunk(4096))
            {
                yield return MftParsedSlice.PackLinks(chunk);
            }
        }

        public MftSliceCompletion Finish() => new(0, []);

        public FileLayoutResult QueryLinks(ulong reference, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public void Dispose()
        {
        }
    }
}
