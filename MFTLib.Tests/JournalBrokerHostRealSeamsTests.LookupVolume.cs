using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests;

public partial class JournalBrokerHostRealSeamsTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task ServeAsync_StartWatch_HoldsOneLookupVolumeFromCatchUpThroughLiveBatches()
    {
        const ulong sequenceOne = 1UL << 48;
        const long tip = 150;
        using var backing = new TempFile();
        var records = MftDumpFixture.StandardRecords();
        using var mounted = new MountedMftFake(MftDumpFixture.Build(MountedMftFake.RecordSize, 12, records));
        var opened = new ConcurrentQueue<SafeFileHandle>();
        var backingPath = backing.Path;
        FileUtilities.Hooks._getVolumeHandle = _ =>
        {
            var handle = File.OpenHandle(backingPath, share: FileShare.ReadWrite);
            opened.Enqueue(handle);
            return handle;
        };
        JournalQueryFake.Serve(journalIdentifier: 7, nextUsn: tip);
        using var idlePipe = await IdleUsnPipe.CreateAsync();
        QueuedUsnReads.Queue(HardLinkBatch(120, sequenceOne | 7));
        var token = TestContext.CancellationToken;
        SafeFileHandle lookup;
        await using (var harness = new HostChannelHarness(cancellationToken: token,
                         host: JournalBrokerHost.CreateDefault(new FakeTimeProvider())))
        {
            var pipe = await harness.OpenWatchChannelAsync('C', new UsnJournalCursor(7, 100));
            await AssertSingleFileNameBatchAsync(pipe, 120,
                new FileNameResolution(7, 1, FileNameLookupOutcome.Resolved, 6, "Notes.txt"), token);
            await HostChannelHarness.ReadFrameAsync<WatchCatchUpProgressFrame>(pipe, token);

            // The tip query and journal enumerator own the first two synchronous opens; the enumerator's overlapped
            // handle comes from IdleUsnPipe through a separate hook.
            Assert.HasCount(3, opened);
            lookup = opened.Last();

            // The MFT grows and record 9's name moves to a new extension record: each batch sees the volume as it is.
            records[9] = records[9] with
            {
                OmitFileName = true,
                AttributeList = true,
                AttributeListEntries = [(0x30, sequenceOne | 13)]
            };
            records[12] = new DumpRecord("new.txt", 5);
            records[13] = new DumpRecord("moved-leaf.txt", 6) { BaseReference = sequenceOne | 9 };
            mounted.Records = MftDumpFixture.Build(MountedMftFake.RecordSize, 16, records);
            await idlePipe.SendAsync(HardLinkBatch(151, sequenceOne | 9));
            await AssertSingleFileNameBatchAsync(pipe, 151,
                new FileNameResolution(9, 1, FileNameLookupOutcome.Resolved, 6, "moved-leaf.txt"), token);
            await HostChannelHarness.ReadFrameAsync<WatchCatchUpProgressFrame>(pipe, token);
            await HostChannelHarness.ReadFrameAsync<CaughtUpFrame>(pipe, token);

            foreach (var nextUsn in new long[] { 160, 170, 180 })
            {
                records[12] = new DumpRecord($"relinked-{nextUsn}.txt", 5);
                mounted.Records = MftDumpFixture.Build(MountedMftFake.RecordSize, 16, records);
                await idlePipe.SendAsync(HardLinkBatch(nextUsn, sequenceOne | 12));
                await AssertSingleFileNameBatchAsync(pipe, nextUsn,
                    new FileNameResolution(12, 1, FileNameLookupOutcome.Resolved, 5, $"relinked-{nextUsn}.txt"), token);
            }

            Assert.HasCount(3, opened, "The batches across the tip and after it open no further volume.");
            Assert.IsFalse(lookup.IsClosed, "The watch holds its lookup volume while it runs.");
        }

        Assert.IsTrue(lookup.IsClosed, "The end of the watch releases its lookup volume.");
    }

    static byte[] HardLinkBatch(long nextUsn, ulong fileReference) =>
        UsnReadBuffers.Build(nextUsn, (fileReference, 5, nextUsn - 1, (uint)UsnReason.HardLinkChange, "removed.txt"));

    static async Task AssertSingleFileNameBatchAsync(Stream pipe, long nextUsn, FileNameResolution expected,
        CancellationToken cancellationToken)
    {
        var batch = await HostChannelHarness.ReadFrameAsync<JournalBatchFrame>(pipe, cancellationToken);
        Assert.AreEqual(new UsnJournalCursor(7, nextUsn), batch.Cursor);
        Assert.HasCount(1, batch.Entries);
        Assert.AreEqual(expected, batch.FileNames.Single());
    }
}
