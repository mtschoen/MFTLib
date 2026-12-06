using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.InlineContentIndexes;

namespace MFTLib.Tests.Index;

/// <summary>
///     A broker-backed source reads inline content through its broker instead of answering
///     <see cref="RootOperationOutcome.NotApplicable" />.
/// </summary>
[TestClass]
public sealed class FileIndexBrokerInlineContentTests
{
    // Every test but the one full-chunk test lowers the chunk limit to this many requests, so a chunk boundary costs
    // a handful of requests instead of a 16 MiB frame and 1,677,720 answers (issue 1186).
    const int SmallChunkLimit = 3;

    static readonly TimeSpan FullChunkHangGuard = TimeSpan.FromSeconds(30);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task IndexSourceOfABrokerProducer_CarriesABrokerInlineContentReader()
    {
        await using var broker = CreateSmallChunkBroker();
        var process = broker.Process;

        var source = new BrokerMftBlockProducer(_ => Task.FromResult(process)).CreateIndexSource();

        Assert.IsInstanceOfType<BrokerInlineContentReader>(source.InlineContentReader);
    }

    [TestMethod]
    [DataRow(0UL)]
    [DataRow(0xA1B2C3D4UL)]
    [DataRow(0x1111111122222222UL)]
    public async Task Read_ThroughABrokerReader_ReturnsTheHostsBytesAndSendsOnlyTheLiveFilesRecords(ulong volumeSerial)
    {
        MftRecordReadRequest[]? hostRequests = null;
        await using var broker = CreateSmallChunkBroker(new()
        {
            ReadInlineContent = (volume, serial, requests, sink, _) =>
            {
                Assert.AreEqual(new VolumeKey(DriveLetter), volume);
                Assert.AreEqual(volumeSerial, serial);
                hostRequests = requests.ToArray();
                AnswerEveryRequest(volume, serial, requests, sink, CancellationToken.None);
            }
        });
        var process = broker.Process;
        using var directory = new TempDirectory();
        var options = new FileIndexOptions
        {
            CacheMode = CacheMode.Disabled,
            MftSource = new MftIndexSource(Produce, inlineContentReader: new BrokerInlineContentReader(_ => Task.FromResult(process)))
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey(DriveLetter), directory.Path, volumeSerial));
        await using var index = await FileIndex.OpenAsync(options, TestContext.CancellationToken);
        var entries = new[] { Entry(index, 8), Entry(index, 6), Entry(index, 10), Entry(index, 7) };
        var results = new List<(int Index, InlineContentOutcome Outcome, byte[] Content)>();

        var result = await index.ReadInlineContentAsync(entries,
            answer => results.Add((answer.Index, answer.Outcome, answer.Content.ToArray())), CancellationToken.None)
            .WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreEqual(RootOperationOutcome.Succeeded, result.Outcome);
        Assert.AreSequenceEqual([new MftRecordReadRequest(7, 3), new MftRecordReadRequest(8, 4)], hostRequests!,
            "the host sees only record and sequence; the caller's positions stay with the index");
        var byPosition = results.OrderBy(answer => answer.Index).ToArray();
        Assert.AreSequenceEqual([0, 1, 2, 3], byPosition.Select(answer => answer.Index));
        Assert.AreSequenceEqual(BitConverter.GetBytes(8L), byPosition[0].Content);
        Assert.AreEqual(InlineContentOutcome.NotInline, byPosition[1].Outcome, "a directory is decided without the broker");
        Assert.AreEqual(InlineContentOutcome.Superseded, byPosition[2].Outcome, "a deleted file is decided without the broker");
        Assert.AreSequenceEqual(BitConverter.GetBytes(7L), byPosition[3].Content);
    }

    [TestMethod]
    public async Task Read_WhenTheBrokerFails_ReportsFailedWithTheHostsMessage()
    {
        await using var broker = CreateSmallChunkBroker(new()
        {
            ReadInlineContent = (_, _, _, _, _) => throw new IOException("the volume went away")
        });
        var process = broker.Process;
        await using var index = await OpenAsync(new BrokerInlineContentReader(_ => Task.FromResult(process)));

        var result = await index.ReadInlineContentAsync([Entry(index, 7)], _ => { }, CancellationToken.None)
            .WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreEqual(RootOperationOutcome.Failed, result.Outcome);
        Assert.AreEqual("the volume went away", result.Failure!.Message);
    }

    // A call with as many record reads as one chunk holds fits one chunk: one channel opens, and every entry is
    // answered.
    [TestMethod]
    public async Task Read_AsManyRecordReadsAsOneChunkHolds_OpensOneChannelAndAnswersEveryEntry()
    {
        var hostReads = 0;
        await using var broker = CreateSmallChunkBroker(new()
        {
            ReadInlineContent = (volume, serial, requests, sink, token) =>
            {
                Interlocked.Increment(ref hostReads);
                AnswerEveryRequest(volume, serial, requests, sink, token);
            }
        });
        var process = broker.Process;
        await using var index = await OpenAsync(new BrokerInlineContentReader(_ => Task.FromResult(process)));
        var entries = Enumerable.Repeat(Entry(index, 7), SmallChunkLimit).ToArray();
        var answered = new bool[entries.Length];
        var answers = 0;

        var result = await index.ReadInlineContentAsync(entries, answer =>
            {
                answers++;
                answered[answer.Index] = true;
            }, CancellationToken.None)
            .WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreEqual(RootOperationOutcome.Succeeded, result.Outcome);
        Assert.AreEqual(1, hostReads, "the whole call fits one chunk, so no second channel opens");
        Assert.AreEqual(SmallChunkLimit, answers);
        Assert.IsTrue(answered.All(done => done), "every entry was answered once");
    }

    // The one test that moves a real full chunk end to end at the default limit: 1,677,720 requests and as many
    // answers encoded, decoded and delivered on both ends of the in-process broker. It runs on Windows Release only,
    // so Debug builds (including Linux coverage and Windows native-coverage) never execute it, while the Windows
    // shipping job runs Release. Its 30 s guard is a hang detector for that single bulk move, not a speed budget: it
    // is never raised to turn a run green, and no assertion reads the clock.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [ReleaseBuildCondition]
    public async Task Read_AsManyRecordReadsAsOneFrameHolds_OpensOneChannelAndAnswersEveryEntry()
    {
        const int chunkLimit = BrokerProtocol.MaximumInlineContentRequestsPerFrame;
        var hostReads = 0;
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (volume, serial, requests, sink, token) =>
            {
                Interlocked.Increment(ref hostReads);
                AnswerEveryRequest(volume, serial, requests, sink, token);
            }
        }));
        var process = broker.Process;
        await using var index = await OpenAsync(new BrokerInlineContentReader(_ => Task.FromResult(process)));
        var entries = Enumerable.Repeat(Entry(index, 7), chunkLimit).ToArray();
        var answered = new bool[entries.Length];
        var answers = 0;

        var result = await index.ReadInlineContentAsync(entries, answer =>
            {
                answers++;
                answered[answer.Index] = true;
            }, CancellationToken.None)
            .WaitAsync(FullChunkHangGuard, TestContext.CancellationToken);

        Assert.AreEqual(RootOperationOutcome.Succeeded, result.Outcome);
        Assert.AreEqual(1, hostReads, "the whole call fits one request frame, so no second channel opens");
        Assert.AreEqual(chunkLimit, answers);
        Assert.IsTrue(answered.All(done => done), "every entry was answered once");
    }

    // Each chunk of a broker read opens and checks the volume on its own channel, and a chunk's answers stream to the
    // handler before the next chunk opens: a refusal of the second chunk fails the call after the first chunk's answers.
    [TestMethod]
    public async Task Read_WhenTheBrokerRefusesTheSecondChunk_FailsAfterDeliveringExactlyTheFirstChunk()
    {
        var hostReads = 0;
        await using var broker = CreateSmallChunkBroker(new()
        {
            ReadInlineContent = (volume, serial, requests, sink, token) =>
            {
                if (Interlocked.Increment(ref hostReads) == 2)
                {
                    throw new IOException("the volume serial no longer matches");
                }

                AnswerEveryRequest(volume, serial, requests, sink, token);
            }
        });
        var process = broker.Process;
        await using var index = await OpenAsync(new BrokerInlineContentReader(_ => Task.FromResult(process)));
        var entries = Enumerable.Repeat(Entry(index, 7), SmallChunkLimit + 1).ToArray();
        var answered = new bool[entries.Length];
        var answers = 0;

        var result = await index.ReadInlineContentAsync(entries, answer =>
            {
                answers++;
                answered[answer.Index] = true;
            }, CancellationToken.None)
            .WaitAsync(HangGuard, TestContext.CancellationToken);

        Assert.AreEqual(RootOperationOutcome.Failed, result.Outcome);
        Assert.AreEqual("the volume serial no longer matches", result.Failure!.Message);
        Assert.AreEqual(2, hostReads, "the second chunk opened its own channel and was refused there");
        Assert.AreEqual(SmallChunkLimit, answers, "exactly the first chunk's answers reached the handler");
        Assert.IsTrue(answered.AsSpan(0, SmallChunkLimit).IndexOf(false) < 0,
            "the first chunk is the first entries: equal records keep input order");
        Assert.IsFalse(answered[^1], "the last entry fell in the refused second chunk");
    }

    [TestMethod]
    public async Task Read_ThroughABrokerReader_HandlerThatCancelsAndThrows_PropagatesItsOwnException()
    {
        await using var broker = CreateSmallChunkBroker(new() { ReadInlineContent = AnswerEveryRequest });
        var process = broker.Process;
        await using var index = await OpenAsync(new BrokerInlineContentReader(_ => Task.FromResult(process)));
        using var cancellation = new CancellationTokenSource();
        var thrown = new InvalidOperationException("handler failed after cancelling");

        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => index.ReadInlineContentAsync([Entry(index, 7), Entry(index, 8)], _ =>
            {
                // ReSharper disable once AccessToDisposedClosure
                cancellation.Cancel();
                throw thrown;
            }, cancellation.Token).WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.AreSame(thrown, failure, "the handler's exception wins over the cancellation that closed the channel");
    }

    [TestMethod]
    public async Task Read_ThroughABrokerReader_CancelledByTheLastAnswer_ThrowsInsteadOfSucceeding()
    {
        await using var broker = CreateSmallChunkBroker(new() { ReadInlineContent = AnswerEveryRequest });
        var process = broker.Process;
        await using var index = await OpenAsync(new BrokerInlineContentReader(_ => Task.FromResult(process)));
        using var cancellation = new CancellationTokenSource();
        var answers = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => index.ReadInlineContentAsync([Entry(index, 7)], _ =>
            {
                answers++;
                // ReSharper disable once AccessToDisposedClosure
                cancellation.Cancel();
            }, cancellation.Token).WaitAsync(HangGuard, TestContext.CancellationToken));

        Assert.AreEqual(1, answers, "the one answer was delivered before the cancellation ended the call");
    }

    static InProcessBroker CreateSmallChunkBroker(BrokerHostOptions? options = null)
    {
        var broker = new InProcessBroker(BrokerHostFactory.Create(options));
        broker.Process.Hooks.InlineContentRequestsPerChunk = SmallChunkLimit;
        return broker;
    }

    static void AnswerEveryRequest(VolumeKey volume, ulong volumeSerial, ReadOnlyMemory<MftRecordReadRequest> requests,
        MftRecordReadSink sink, CancellationToken cancellationToken)
    {
        var requestIndex = 0;
        foreach (var request in requests.Span)
        {
            sink(requestIndex++, InlineContentOutcome.Returned, BitConverter.GetBytes(request.RecordNumber));
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    sealed class ReleaseBuildConditionAttribute : ConditionBaseAttribute
    {
        public ReleaseBuildConditionAttribute() : base(ConditionMode.Include)
        {
            IgnoreMessage = "Runs only in Release builds.";
        }

        public override string GroupName => nameof(ReleaseBuildConditionAttribute);

        public override bool IsConditionMet =>
#if DEBUG
            false;
#else
            true;
#endif
    }
}
