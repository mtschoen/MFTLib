using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// A failed group read of many records is answered across several native calls: each call makes a bounded number of
// single-record rereads, hands back a salvage cursor, and the next call skips the group read. The limit is a count.
public sealed partial class InlineContentReaderStateTests
{
    // kMaximumRereadsPerCall in MFTLibNative/mft/mft.inline_content.cpp.
    const int RereadsPerCall = 256;

    sealed record NativeCallTrace(ulong CallSalvageEnd, ulong ReadCalls,
        ulong ResultSalvageEnd);

    static List<NativeCallTrace> TraceNativeCalls()
    {
        var trace = new List<NativeCallTrace>();
        var native = MFTLibNative.Hooks._readMftInlineContent;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            native(reader, ref call, out result);
            trace.Add(new NativeCallTrace(call.SalvageEnd, result.ReadCalls,
                result.SalvageEnd));
        };
        return trace;
    }

    [TestMethod]
    [DataRow(0b1UL, DisplayName = "only the group read fails")]
    [DataRow(0b100001UL, DisplayName = "the group read and one record's own read fail")]
    public void Read_FailedGroupReadOfManyRecords_IsAnsweredInBoundedCallsWithoutASecondGroupRead(ulong failingReads)
    {
        const int firstRecord = 16;
        const int wanted = 600;
        var records = Files(firstRecord + wanted, 40);
        var path = WriteDump(SalvageRecordSize, firstRecord + wanted, records);
        var trace = TraceNativeCalls();
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenInlineContentReader();
        NativeTestHooks.NativeSetReadFailMask(failingReads);

        var answers = ReadOpen(reader, Enumerable.Range(firstRecord, wanted).Select(number => (long)number).ToArray());

        Assert.AreEqual(3, trace.Count, "600 records at 256 rereads a call");
        Assert.AreEqual(1UL + RereadsPerCall, trace[0].ReadCalls, "the group read, then at most the limit of rereads");
        Assert.AreEqual((ulong)RereadsPerCall, trace[1].ReadCalls, "no second group read");
        Assert.AreEqual((ulong)(wanted - (2 * RereadsPerCall)), trace[2].ReadCalls, "no second group read");
        Assert.AreEqual((ulong)wanted, trace[0].ResultSalvageEnd, "the failed group's requests end at the last one");
        Assert.AreEqual((ulong)wanted, trace[1].CallSalvageEnd, "the cursor is handed back");
        Assert.AreEqual((ulong)wanted, trace[1].ResultSalvageEnd);
        Assert.AreEqual(0UL, trace[2].ResultSalvageEnd, "the last call finishes the group");
        Assert.AreEqual(1L + wanted, reader.NativeReadCalls);
        for (var position = 0; position < wanted; position++)
        {
            var failed = position + 1 < 64 && (failingReads & (1UL << (position + 1))) != 0;
            Assert.AreEqual(failed ? InlineContentOutcome.Unreadable : InlineContentOutcome.Returned,
                answers[position].Outcome, $"record {firstRecord + position}");
            CollectionAssert.AreEqual(failed ? [] : records[firstRecord + position].Content, answers[position].Content,
                $"record {firstRecord + position}");
        }
    }

    [TestMethod]
    public void Read_SalvageCursorWithOneRecordLeft_ReadsThatRecord()
    {
        const int firstRecord = 16;
        const int wanted = RereadsPerCall + 1;
        var records = Files(firstRecord + wanted, 40);
        var path = WriteDump(SalvageRecordSize, firstRecord + wanted, records);
        var trace = TraceNativeCalls();
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenInlineContentReader();
        NativeTestHooks.NativeSetReadFailMask(0b1UL);

        var answers = ReadOpen(reader, Enumerable.Range(firstRecord, wanted).Select(number => (long)number).ToArray());

        Assert.AreEqual(2, trace.Count);
        Assert.AreEqual((ulong)wanted, trace[0].ReadCalls, "the group read, then the limit of rereads");
        Assert.AreEqual(1UL, trace[1].ReadCalls, "the one remaining record is read on its own");
        Assert.AreEqual((ulong)wanted, trace[1].CallSalvageEnd, "the cursor is handed back");
        Assert.AreEqual(0UL, trace[1].ResultSalvageEnd, "the last call clears the cursor");
        Assert.AreEqual(InlineContentOutcome.Returned, answers[^1].Outcome);
        CollectionAssert.AreEqual(records[firstRecord + wanted - 1].Content, answers[^1].Content);
    }

    [TestMethod]
    public void Read_SalvageCursorPastTheRequestCount_IsRejectedAsInvalidArguments()
    {
        const ulong cursor = 1000;
        var path = WriteDump(SalvageRecordSize, 64, Files(64, 40));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            call.SalvageEnd = cursor;
            native(reader, ref call, out result);
        };
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenInlineContentReader();

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => ReadOpen(reader, 20, 21, 22));

        StringAssert.Contains(failure.Message, "invalid");
    }

    [TestMethod]
    public void Read_SalvageCursorNotAboveTheStartIndex_IsRejectedAsInvalidArguments()
    {
        var path = WriteDump(SalvageRecordSize, 64, Files(64, 40));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            call.StartIndex = 1;
            call.SalvageEnd = 1;
            native(reader, ref call, out result);
        };
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenInlineContentReader();

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() => ReadOpen(reader, 20, 21, 22));

        StringAssert.Contains(failure.Message, "invalid");
    }
}
