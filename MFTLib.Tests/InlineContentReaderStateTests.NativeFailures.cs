using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public sealed partial class InlineContentReaderStateTests
{
    [TestMethod]
    public void Read_RecordPastTheEndOfAFragmentedMft_IsSuperseded()
    {
        var mft = MftDumpFixture.Build(1024, 64, Files(64, 40));
        var path = Path.Combine(_directory.Path, "fragmented.img");
        FragmentedNtfsImage.Write(path, mft, firstRunRecords: 32, holeClusters: 3);
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(1024);

        using var image = File.OpenHandle(path);
        using var reader = NativeMftRecordReader.Open(image);
        InlineContentOutcome? outcome = null;
        reader.ReadContent([new MftRecordReadRequest(64, 1)], (_, found, _) => outcome = found, CancellationToken.None);

        Assert.AreEqual(InlineContentOutcome.Superseded, outcome);
        Assert.AreEqual(0, reader.NativeReadCalls, "a record past the end costs no read");
    }

    [TestMethod]
    public void Open_HandleThatIsNotAnNtfsVolume_FailsWithTheNativeMessage()
    {
        var path = Path.Combine(_directory.Path, "not-ntfs.img");
        File.WriteAllBytes(path, new byte[8192]);
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(1024);
        using var image = File.OpenHandle(path);

        var failure = Assert.ThrowsExactly<IOException>(() => NativeMftRecordReader.Open(image));

        Assert.AreEqual("Volume is not NTFS", failure.Message);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public void Read_AReadThatFails_MakesOnlyItsOwnRecordsUnreadable(int failingRead)
    {
        var records = Files(4096, 32);
        var path = WriteDump(1024, 4096, records);
        // Records far apart are separate reads, so the Nth read is the Nth record.
        NativeTestHooks.NativeSetReadFailCountdown(failingRead);

        var answers = InlineContentDump.Read(path, CancellationToken.None, (100, 1), (2100, 1), (4000, 1)).Answers;

        for (var index = 0; index < answers.Length; index++)
        {
            Assert.AreEqual(index == failingRead - 1 ? InlineContentOutcome.Unreadable : InlineContentOutcome.Returned,
                answers[index].Outcome, $"answer {index}");
        }
    }

    [TestMethod]
    public void Read_CancelledBeforeItStarts_ThrowsWithoutAnswering()
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(
            () => InlineContentDump.Read(path, cancellation.Token, (20, 1), (21, 1)));
    }

    [TestMethod]
    public void Read_CancelledInsideTheNativeRead_ThrowsOperationCanceled()
    {
        var path = WriteDump(1024, 4096, Files(4096, 32));
        // Records a megabyte apart are separate reads; the second cancellation check reports cancelled.
        NativeTestHooks.NativeSetCancelCheckCountdown(2);

        Assert.ThrowsExactly<OperationCanceledException>(
            () => InlineContentDump.Read(path, CancellationToken.None, (100, 1), (2100, 1), (4000, 1)));
    }

    [TestMethod]
    public void Read_RequestsOutOfOrder_AreRefusedByTheNativeCall()
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenMftRecordReader();
        var outOfOrder = new[] { new MftRecordReadRequest(21, 1), new MftRecordReadRequest(20, 1) };

        var failure = Assert.ThrowsExactly<InvalidOperationException>(
            () => reader.ReadContent(outOfOrder, (_, _, _) => { }, CancellationToken.None));

        Assert.AreEqual("The requests are not in ascending record order", failure.Message);
    }

    [TestMethod]
    public void Read_ExpectedSequenceNumberWiderThanSixteenBits_IsSuperseded()
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            SetExpectedSequenceNumber(call.Requests, 0x10001);
            native(reader, ref call, out result);
        };

        var answer = InlineContentDump.Read(path, CancellationToken.None, (20, 1)).Answers[0];

        Assert.AreEqual(InlineContentOutcome.Superseded, answer.Outcome,
            "the record's sequence number is 1, and 0x10001 is not 1");
    }

    [TestMethod]
    public void Read_ContentThatFillsTheBuffer_LeavesTheUnansweredRequestNotReturned()
    {
        const int recordCount = 16 + 40;
        var path = WriteDump(4096, recordCount, Files(recordCount, 3500, 4096));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        var unanswered = new List<uint>();
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            call.BufferLength = MFTLibNative.MinimumInlineContentBufferBytes;
            native(reader, ref call, out result);
            if (result.NextRequest < call.RequestCount)
            {
                unanswered.Add(OutcomeAt(call.Requests, result.NextRequest));
            }
        };
        var requests = Everything(16, recordCount);
        var delivered = 0;

        using (var input = MftDumpInput.Open(path))
        using (var reader = input.OpenMftRecordReader())
        {
            reader.ReadContent(requests, (_, outcome, _) =>
            {
                delivered++;
                Assert.AreEqual(InlineContentOutcome.Returned, outcome);
            }, CancellationToken.None);
        }

        Assert.AreEqual(requests.Length, delivered);
        Assert.IsNotEmpty(unanswered, "the 64 KiB buffer filled before the last request");
        Assert.IsTrue(unanswered.All(outcome => outcome != (uint)InlineContentOutcome.Returned),
            "a request the call did not answer must not read as a returned answer with no content");
    }

    [TestMethod]
    [DataRow("offset-overflow", "lies outside its buffer")]
    [DataRow("length-past-buffer", "lies outside its buffer")]
    [DataRow("unknown-outcome", "returned outcome 99")]
    [DataRow("no-progress", "no consistent progress")]
    [DataRow("progress-past-count", "no consistent progress")]
    [DataRow("bytes-past-buffer", "no consistent progress")]
    public void Read_NativeAnswerThatIsInconsistent_IsRefused(string tamper, string expectedMessage)
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            native(reader, ref call, out result);
            Tamper(tamper, call.Requests, ref result);
        };

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => InlineContentDump.Read(path, CancellationToken.None, (20, 1)).Answers);

        Assert.Contains(expectedMessage, failure.Message);
    }

    [TestMethod]
    public void Read_NativeResultThatSaysCancelled_ThrowsOperationCanceled()
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            native(reader, ref call, out result);
            result.Cancelled = 1;
        };

        Assert.ThrowsExactly<OperationCanceledException>(() => InlineContentDump.Read(path, CancellationToken.None, (20, 1)).Answers);
    }

    [TestMethod]
    public void Read_CancelledWhileAnswersAreDelivered_StopsWithinTheCheckInterval()
    {
        const int recordCount = 16 + 5000;
        var path = WriteDump(1024, recordCount, Files(recordCount, 8));
        var delivered = 0;

        Assert.ThrowsExactly<OperationCanceledException>(() => ReadCancellingOnTheFirstAnswer(path, recordCount, () => delivered++));

        Assert.AreEqual(4096, delivered, "one native call answered all 5000; the token is looked at every 4096 answers");
    }

    // Reads every file of the dump and cancels the token from inside the handler of the first answer.
    void ReadCancellingOnTheFirstAnswer(string path, int recordCount, Action onAnswer)
    {
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenMftRecordReader();
        reader.ReadContent(Everything(16, recordCount), (_, _, _) =>
        {
            onAnswer();
            _cancellation.Cancel();
        }, _cancellation.Token);
    }

    static unsafe void SetExpectedSequenceNumber(IntPtr requests, uint sequenceNumber) =>
        ((MftInlineRequest*)requests)[0].ExpectedSequenceNumber = sequenceNumber;

    static unsafe void SetRecordNumber(IntPtr requests, int index, ulong recordNumber) =>
        ((MftInlineRequest*)requests)[index].RecordNumber = recordNumber;

    static unsafe uint OutcomeAt(IntPtr requests, ulong index) => ((MftInlineRequest*)requests)[index].Outcome;

    // Corrupts the answer of the one-request read the way a damaged native result would.
    static unsafe void Tamper(string kind, IntPtr requests, ref MftInlineReadResult result)
    {
        var request = (MftInlineRequest*)requests;
        switch (kind)
        {
            case "offset-overflow":
                request->ContentOffset = ulong.MaxValue - 3;
                request->ContentLength = 8;
                break;
            case "length-past-buffer":
                request->ContentOffset = 0;
                request->ContentLength = uint.MaxValue;
                break;
            case "unknown-outcome":
                request->Outcome = 99;
                break;
            case "no-progress":
                result.NextRequest = 0;
                break;
            case "progress-past-count":
                result.NextRequest = 2;
                break;
            case "bytes-past-buffer":
                result.BytesUsed = ulong.MaxValue;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }
}
