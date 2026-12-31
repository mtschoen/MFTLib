using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace MFTLib.Tests.TestSupport;

sealed record BrokerHostOptions
{
    public Func<VolumeKey, UsnJournalCursor>? QueryCursor { get; init; }
    public Func<ulong, CancellationToken, FileLinksAnswer?>? QueryLinks { get; init; }
    public MftRecordBatchSource? ScanVolume { get; init; }
    public Func<VolumeKey, UsnJournalCursor, int,
        (UsnJournalEntry[] Entries, UsnJournalCursor Updated)>? ReadJournal
    { get; init; }
    public Func<VolumeKey, UsnJournalCursor, ISourceOperationReporter, CancellationToken,
        IAsyncEnumerable<(UsnJournalEntry[] Entries, UsnJournalCursor Cursor)>>? WatchVolume
    { get; init; }
    public Func<VolumeKey, NtfsVolumeInformation>? QueryVolumeInformation { get; init; }
    public Func<VolumeKey, long, long, bool, UsnJournalGrowthResult>? GrowUsnJournal { get; init; }
    public Action<VolumeKey, ulong>? ScanOpened { get; init; }
    public Action<VolumeKey, ulong, ReadOnlyMemory<MftRecordReadRequest>, MftRecordReadSink, CancellationToken>? ReadInlineContent { get; init; }
    public int? ProcessorCount { get; init; } = 4;
    public TimeProvider? TimeProvider { get; init; }
}

static class BrokerHostFactory
{
    public static JournalBrokerHost Create(BrokerHostOptions? options = null)
    {
        options ??= new BrokerHostOptions();
        return new JournalBrokerHost(new ScriptedVolumeAccess
        {
            CursorQuery = options.QueryCursor ?? (_ => new UsnJournalCursor(7, 1000)),
            RecordBatches = options.ScanVolume ?? ((_, _, _, _, _, _) =>
                [[Record(5, ".", 3)], [Record(20, "file.txt")]]),
            JournalRead = options.ReadJournal ?? ((_, since, _) => ([], since)),
            JournalWatch = options.WatchVolume ?? ScriptedVolumeAccess.UnsupportedWatch,
            VolumeInformation = options.QueryVolumeInformation ?? (_ => new NtfsVolumeInformation(1024 * 1000, 1024)),
            ScanOpened = options.ScanOpened,
            QueryLinks = options.QueryLinks,
            JournalGrow = options.GrowUsnJournal ?? ScriptedVolumeAccess.UnsupportedGrow,
            InlineContentRead = options.ReadInlineContent ?? ScriptedVolumeAccess.UnsupportedInlineContentRead
        }, options.TimeProvider ?? new FakeTimeProvider(), options.ProcessorCount);
    }

    public static MftRecord Record(ulong recordNumber, string name, ushort flags = 1)
    {
        return new MftRecord(recordNumber, 5, new MftRecordFields(flags, modifiedFileTime: RowWriting.KnownFileTime), name);
    }

    public static NtfsVolumeInformation NoVolumeInformation(VolumeKey volume)
    {
        throw new NotSupportedException("Broker has no volume information source");
    }
}
