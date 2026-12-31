using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The broker re-reads the surviving name and parent of each file a watch batch reports a hard-link change for,
///     ships the answers with the batch, and the index applies them
///     (issue 1008). The host's
///     record read is the synthetic seam: it answers in the native reader's shape, a parent file reference followed
///     by the name's UTF-16 units.
/// </summary>
[TestClass]
public sealed class BrokerHardLinkWatchTests
{
    public TestContext TestContext { get; set; } = null!;

    const uint RootRecord = 5;
    const uint OldParentRecord = 20;
    const uint NewParentRecord = 21;
    const uint ChildRecord = 30;
    const uint OtherRecord = 31;
    const ushort ChildSequence = 6;
    const string ChildName = "AppIcon.scale-125.png";

    static readonly DateTime ChangeMoment = new(2026, 11, 18, 6, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public async Task Host_LooksUpEachHardLinkedFileOncePerBatch_AndShipsTheAnswersWithIt()
    {
        var lookups = new ConcurrentQueue<MftRecordReadRequest[]>();
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken, seams: new ScriptedBrokerSeams
        {
            ReadFileNames = (_, requests, sink, _) =>
            {
                lookups.Enqueue(requests.ToArray());
                var requestIndex = 0;
                foreach (var request in requests.Span)
                {
                    sink(requestIndex++, InlineContentOutcome.Returned,
                        NativeName(NewParentRecord, 25, request.RecordNumber == ChildRecord ? ChildName : "other.png"));
                }
            }
        });
        var (reader, run) = await StartReadingAsync(harness);
        await using var _ = reader.ConfigureAwait(false);

        run.Push([
            Entry(OtherRecord, NewParentRecord, "other.png", UsnReason.HardLinkChange, sequence: 2),
            Entry(ChildRecord, NewParentRecord, ChildName, UsnReason.HardLinkChange),
            Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange | UsnReason.Close),
            Entry(40, RootRecord, "plain.txt", UsnReason.DataExtend)
        ], nextUsn: 110);
        var batch = await WatchReads.NextBatchAsync(reader, TestContext.CancellationToken);

        var requested = lookups.Single();
        CollectionAssert.AreEqual(new long[] { ChildRecord, OtherRecord }, requested.Select(request => request.RecordNumber).ToArray(),
            "one ascending request per hard-linked file, none for the other entries");
        CollectionAssert.AreEqual(new ushort[] { ChildSequence, 2 }, requested.Select(request => request.SequenceNumber).ToArray());
        CollectionAssert.AreEqual(new[]
        {
            new FileNameResolution(ChildRecord, ChildSequence, FileNameLookupOutcome.Resolved, NewParentRecord, ChildName),
            new FileNameResolution(OtherRecord, 2, FileNameLookupOutcome.Resolved, NewParentRecord, "other.png")
        }, batch.FileNames.ToArray());
    }

    [TestMethod]
    public async Task Host_BatchWithoutHardLinkChanges_LooksNothingUp()
    {
        var lookups = new int[1];
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken, tip: new(7, 110),
            seams: new ScriptedBrokerSeams
            {
                OpenFileNameLookup = (_, _) =>
                {
                    Interlocked.Increment(ref lookups[0]);
                    throw new InvalidOperationException("A plain batch does not need the MFT.");
                }
            });
        var (reader, run) = await StartReadingAsync(harness, alreadyCaughtUp: false);
        await using var _ = reader.ConfigureAwait(false);

        run.Push(40, "plain.txt", nextUsn: 110);
        var batch = await WatchReads.NextBatchAsync(reader, TestContext.CancellationToken);

        Assert.IsEmpty(batch.FileNames);
        Assert.IsInstanceOfType<VolumeCatchUpProgress>(await WatchReads.NextAsync(reader, TestContext.CancellationToken));
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, TestContext.CancellationToken));
        Assert.AreEqual(0, Volatile.Read(ref lookups[0]));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "catch-up journal read faults")]
    [DataRow(false, DisplayName = "client disconnects mid-catch-up")]
    public async Task Host_WatchEndsBeforeTip_ReleasesLookupAndNextWatchOpensItsOwn(bool fault)
    {
        var token = TestContext.CancellationToken;
        var lookups = new ConcurrentQueue<ObservedLookup>();
        await using var harness = new ScriptedWatchBrokerHarness(token, tip: new(7, 130),
            seams: new ScriptedBrokerSeams
            {
                OpenFileNameLookup = (_, _) =>
                {
                    var lookup = new ObservedLookup();
                    lookups.Enqueue(lookup);
                    return lookup;
                }
            });
        var entry = Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange);
        var (reader, run) = await StartReadingAsync(harness, alreadyCaughtUp: false);
        ObservedLookup original;
        await using (reader.ConfigureAwait(false))
        {
            run.Push([entry], nextUsn: 110);
            await WatchReads.NextBatchAsync(reader, token);
            Assert.IsInstanceOfType<VolumeCatchUpProgress>(await WatchReads.NextAsync(reader, token));
            original = lookups.Single();
            Assert.IsFalse(original.Closed.IsCompleted, "The watch still owns its lookup.");
            if (fault)
            {
                run.Fail(new IOException("journal read failed"));
                var exception = await Assert.ThrowsExactlyAsync<VolumeWatchFaultException>(
                    () => reader.MoveNextAsync().AsTask());
                Assert.AreEqual("journal read failed", exception.Message);
            }
        }
        await original.Closed.WaitAsync(token);

        var (nextReader, nextRun) = await StartReadingAsync(harness, alreadyCaughtUp: false, runNumber: 2);
        await using (nextReader.ConfigureAwait(false))
        {
            nextRun.Push([entry], nextUsn: 130);
            var batch = await WatchReads.NextBatchAsync(nextReader, token);
            Assert.AreEqual(new FileNameResolution(ChildRecord, ChildSequence, FileNameLookupOutcome.Resolved,
                NewParentRecord, ChildName), batch.FileNames.Single());
            Assert.HasCount(2, lookups);
        }

        await lookups.Last().Closed.WaitAsync(token);
    }

    /// <summary>Catch-up, the batch that reaches the tip and every live batch read through the lookup the first one opened.</summary>
    [TestMethod]
    public async Task Host_HardLinkBatchesBelowAcrossAndAboveTheTip_ShareOneLookup()
    {
        var token = TestContext.CancellationToken;
        var lookups = new ConcurrentQueue<ObservedLookup>();
        await using var harness = HarnessCountingLookups(lookups, tip: new(7, 150));
        var (reader, run) = await StartReadingAsync(harness, alreadyCaughtUp: false);
        await using (reader.ConfigureAwait(false))
        {
            foreach (var nextUsn in new long[] { 120, 151, 160, 170, 180 })
            {
                run.Push([Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange, usn: nextUsn - 1)], nextUsn);
                var batch = await WatchReads.NextBatchAsync(reader, token);
                Assert.AreEqual(ChildName, batch.FileNames.Single().Name);
                if (nextUsn <= 151)
                {
                    Assert.IsInstanceOfType<VolumeCatchUpProgress>(await WatchReads.NextAsync(reader, token));
                }

                if (nextUsn == 151)
                {
                    Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, token));
                }
            }

            Assert.HasCount(1, lookups, "Five batches, three of them live, open one lookup.");
            Assert.AreEqual(5, lookups.Single().Reads);
            Assert.IsFalse(lookups.Single().Closed.IsCompleted, "The watch holds the lookup while it runs.");
        }

        await lookups.Single().Closed.WaitAsync(token);
    }

    [TestMethod]
    public async Task Host_LookupFails_IsReleasedAndTheNextBatchOpensAnother()
    {
        var token = TestContext.CancellationToken;
        var lookups = new ConcurrentQueue<ObservedLookup>();
        await using var harness = HarnessCountingLookups(lookups, failFirst: true);
        var (reader, run) = await StartReadingAsync(harness);
        await using var _ = reader.ConfigureAwait(false);
        var entry = Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange);

        run.Push([entry], nextUsn: 110);
        Assert.AreEqual(FileNameLookupOutcome.Unreadable, (await WatchReads.NextBatchAsync(reader, token)).FileNames.Single().Outcome);
        Assert.IsTrue(lookups.Single().Closed.IsCompleted, "The failed lookup is released before its batch is sent.");
        run.Push([entry], nextUsn: 120);

        Assert.AreEqual(ChildName, (await WatchReads.NextBatchAsync(reader, token)).FileNames.Single().Name);
        Assert.HasCount(2, lookups);
    }

    ScriptedWatchBrokerHarness HarnessCountingLookups(ConcurrentQueue<ObservedLookup> lookups,
        UsnJournalCursor? tip = null, bool failFirst = false)
    {
        var seams = new ScriptedBrokerSeams
        {
            OpenFileNameLookup = (_, _) =>
            {
                var lookup = new ObservedLookup { Fails = failFirst && lookups.IsEmpty };
                lookups.Enqueue(lookup);
                return lookup;
            }
        };
        return new ScriptedWatchBrokerHarness(TestContext.CancellationToken, tip: tip, seams: seams);
    }

    sealed class ObservedLookup : IFileNameLookup
    {
        readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Closed => _closed.Task;
        internal bool Fails { get; init; }
        internal int Reads { get; private set; }

        public void Read(ReadOnlyMemory<MftRecordReadRequest> requests, MftRecordReadSink sink,
            CancellationToken cancellationToken)
        {
            Assert.IsFalse(Closed.IsCompleted);
            if (Fails)
            {
                throw new IOException("the volume went away");
            }

            Reads++;
            sink(0, InlineContentOutcome.Returned, NativeName(NewParentRecord, 25, ChildName));
        }

        public void Dispose() => _closed.SetResult();
    }

    /// <summary>A lookup that throws, or answers only part of a batch, leaves the rest unreadable and the watch running.</summary>
    [TestMethod]
    [DataRow(true, DisplayName = "lookup throws")]
    [DataRow(false, DisplayName = "lookup answers one file")]
    [DataRow(false, true, DisplayName = "lookup has no source")]
    public async Task Host_LookupThatFails_ShipsTheUnansweredFilesUnreadable(bool throws, bool useDefault = false)
    {
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken, seams: new ScriptedBrokerSeams
        {
            ReadFileNames = useDefault ? null : (_, _, sink, _) =>
            {
                if (throws)
                {
                    throw new IOException("the volume went away");
                }

                sink(0, InlineContentOutcome.Superseded, []);
            }
        });
        var (reader, run) = await StartReadingAsync(harness);
        await using var _ = reader.ConfigureAwait(false);

        run.Push([
            Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange),
            Entry(OtherRecord, OldParentRecord, "other.png", UsnReason.HardLinkChange)
        ], nextUsn: 110);
        var batch = await WatchReads.NextBatchAsync(reader, TestContext.CancellationToken);
        run.Push(40, "after.txt", nextUsn: 120);

        Assert.AreEqual(throws || useDefault ? FileNameLookupOutcome.Unreadable : FileNameLookupOutcome.Superseded,
            batch.FileNames[0].Outcome);
        Assert.AreEqual(FileNameLookupOutcome.Unreadable, batch.FileNames[1].Outcome);
        Assert.AreEqual("after.txt", (await WatchReads.NextBatchAsync(reader, TestContext.CancellationToken)).Entries.Single().FileName,
            "the watch keeps running after a failed lookup");
    }

    /// <summary>
    ///     A lookup that answers the second file by its request index and then throws keeps that exact answer: the
    ///     index names the file in the host's sorted list, and only the unanswered file becomes unreadable.
    /// </summary>
    [TestMethod]
    public async Task Host_LookupAnswersIndexOneThenThrows_KeepsThatAnswerAndShipsTheOtherUnreadable()
    {
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken, seams: new ScriptedBrokerSeams
        {
            ReadFileNames = (_, _, sink, _) =>
            {
                sink(1, InlineContentOutcome.Returned, NativeName(NewParentRecord, 25, "other.png"));
                throw new IOException("the volume went away");
            }
        });
        var (reader, run) = await StartReadingAsync(harness);
        await using var _ = reader.ConfigureAwait(false);

        run.Push([
            Entry(OtherRecord, OldParentRecord, "other.png", UsnReason.HardLinkChange, sequence: 2),
            Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange)
        ], nextUsn: 110);
        var batch = await WatchReads.NextBatchAsync(reader, TestContext.CancellationToken);
        run.Push(40, "after.txt", nextUsn: 120);

        CollectionAssert.AreEqual(new[]
        {
            FileNameResolution.Unreadable(ChildRecord, ChildSequence),
            new FileNameResolution(OtherRecord, 2, FileNameLookupOutcome.Resolved, NewParentRecord, "other.png")
        }, batch.FileNames.ToArray(), "request index one is the second file in record order");
        Assert.AreEqual("after.txt", (await WatchReads.NextBatchAsync(reader, TestContext.CancellationToken)).Entries.Single().FileName,
            "the watch keeps running after the lookup threw");
    }

    /// <summary>
    ///     The issue's shape end to end: a scanned file is hard-linked into the new version's directory, its old link
    ///     is removed, the old directory is deleted and a file reuses its record. The index roots the file under the
    ///     parent the broker read back, not under the reused record.
    /// </summary>
    [TestMethod]
    public async Task LinkAddedInNewParentThenOldLinkRemoved_OverTheBroker_RootsTheRowUnderTheSurvivingParent()
    {
        using var roots = new TempDirectory("broker-hard-link-roots");
        using var cache = new TempDirectory("broker-hard-link-cache", create: false);
        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken, scanVolume: ScanWithChildUnderOldParent,
            seams: new ScriptedBrokerSeams
            {
                ReadFileNames = (_, requests, sink, _) =>
                {
                    var requestIndex = 0;
                    foreach (var _ in requests.Span)
                    {
                        sink(requestIndex++, InlineContentOutcome.Returned, NativeName(NewParentRecord, 25, ChildName));
                    }
                }
            });
        var token = harness.CancellationToken;
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource();
        var rootDirectory = Directory.CreateDirectory(Path.Combine(roots.Path, "T")).FullName;
        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            CacheDirectory = cache.Path,
            CacheMode = CacheMode.Disabled,
            MftSource = new MftIndexSource(source.Producer, source.WatchSource)
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), rootDirectory, 123u)), token);
        await index.StartWatchingAsync(token);
        var run = await harness.Watch('T').RunAsync(1);
        var reused = ChangeSignal.WhenApplied(index, "servicehub.config.json", TestContext.CancellationToken);

        run.Push([
            Entry(ChildRecord, NewParentRecord, ChildName, UsnReason.HardLinkChange),
            Entry(ChildRecord, NewParentRecord, ChildName, UsnReason.HardLinkChange | UsnReason.Close),
            Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange),
            Entry(ChildRecord, OldParentRecord, ChildName, UsnReason.HardLinkChange | UsnReason.Close),
            Entry(OldParentRecord, RootRecord, "OldVersion", UsnReason.FileDelete | UsnReason.Close, sequence: 3,
                FileAttributes.Directory),
            Entry(OldParentRecord, NewParentRecord, "servicehub.config.json", UsnReason.FileCreate | UsnReason.Close,
                sequence: 4)
        ], nextUsn: 200);
        await reused;

        var child = index.Search(new SearchQuery(ChildName, NameMatchMode.Exact), token).Single();
        Assert.AreEqual(Path.Combine(rootDirectory, "NewVersion", ChildName), child.Path);
        await index.StopWatchingAsync(token);
    }

    static IEnumerable<IReadOnlyList<MftRecord>> ScanWithChildUnderOldParent(VolumeKey volume,
        ParseThreadAllowance parseThreads, BlockWriteReporting reporting, MftScanOptions scanOptions,
        Action<long> recordsOmitted, CancellationToken cancellationToken)
    {
        const ushort inUseDirectory = 3;
        yield return
        [
            new MftRecord(RootRecord, RootRecord, new MftRecordFields(inUseDirectory, FileAttributes.Directory, sequenceNumber: 5), "."),
            new MftRecord(OldParentRecord, RootRecord,
                new MftRecordFields(inUseDirectory, FileAttributes.Directory, sequenceNumber: 3), "OldVersion"),
            new MftRecord(NewParentRecord, RootRecord,
                new MftRecordFields(inUseDirectory, FileAttributes.Directory, sequenceNumber: 25), "NewVersion"),
            new MftRecord(ChildRecord, OldParentRecord,
                new MftRecordFields(1, FileAttributes.Archive, size: 100, sequenceNumber: ChildSequence), ChildName)
        ];
    }

    static async Task<(IAsyncEnumerator<WatchStreamItem> Reader, ScriptedWatchRun Run)> StartReadingAsync(
        ScriptedWatchBrokerHarness harness, bool alreadyCaughtUp = true, int runNumber = 1)
    {
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource().WatchSource!;
        var token = harness.CancellationToken;
        var handle = await source.StartAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 100)), token);
        var reader = new DisposingReader(handle, handle.ReadAsync(token).GetAsyncEnumerator(token));
        var run = await harness.Watch('C').RunAsync(runNumber);
        if (alreadyCaughtUp)
        {
            Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, token));
        }
        return (reader, run);
    }

    /// <summary>The native record reader's file name answer: the parent file reference, then the name's UTF-16 units.</summary>
    static byte[] NativeName(ulong parentRecord, ushort parentSequence, string name)
    {
        var answer = new byte[8 + (name.Length * 2)];
        BinaryPrimitives.WriteUInt64LittleEndian(answer, parentRecord | ((ulong)parentSequence << 48));
        Encoding.Unicode.GetBytes(name).CopyTo(answer, 8);
        return answer;
    }

    static UsnJournalEntry Entry(ulong recordNumber, ulong parentRecordNumber, string fileName, UsnReason reason,
        ushort sequence = ChildSequence, FileAttributes attributes = FileAttributes.Archive, long usn = 1) =>
        new UsnJournalEntry(new UsnJournalEntryOptions
        {
            RecordNumber = recordNumber,
            ParentRecordNumber = parentRecordNumber,
            SequenceNumber = sequence,
            Usn = usn,
            TimestampUtc = ChangeMoment,
            Reason = reason,
            FileAttributes = attributes,
            FileName = fileName
        });

    /// <summary>A watch reader that also disposes the watch handle it reads.</summary>
    sealed class DisposingReader(IIndexVolumeWatch handle, IAsyncEnumerator<WatchStreamItem> inner)
        : IAsyncEnumerator<WatchStreamItem>
    {
        public WatchStreamItem Current => inner.Current;

        public ValueTask<bool> MoveNextAsync() => inner.MoveNextAsync();

        public async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            await handle.DisposeAsync();
        }
    }
}
