using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// The native call checks the whole request array once, on its first call: the kinds the requests ask, and an
// array with no requests at all.
public sealed partial class InlineContentReaderStateTests
{
    [TestMethod]
    public void Read_NativeOperationThrows_ReportsFailureBeforeAnswering()
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenMftRecordReader();
        var requests = new[] { new MftRecordReadRequest(20, 1) };
        NativeTestHooks.NativeSetAllocFailCountdown(NativeTestHooks.InlineReadException);

        var failure = Assert.ThrowsExactly<InvalidOperationException>(
            () => reader.ReadContent(requests, (_, _, _) => Assert.Fail("The failed read must not answer."),
                CancellationToken.None));

        Assert.AreEqual("Out of memory in native operation", failure.Message);
    }

    [TestMethod]
    [DataRow(0u, 1u, DisplayName = "a file name request after a content request")]
    [DataRow(1u, 0u, DisplayName = "a content request after a file name request")]
    [DataRow(7u, 7u, DisplayName = "an unknown kind on every request")]
    [DataRow(0u, 7u, DisplayName = "an unknown kind after a known one")]
    public void Read_RequestsThatDoNotAllAskOneKnownKind_AreRefusedByTheNativeCall(uint firstKind, uint secondKind)
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        var answered = 0;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            SetKinds(call.Requests, firstKind, secondKind);
            native(reader, ref call, out result);
        };
        using var input = MftDumpInput.Open(path);
        using var reader = input.OpenMftRecordReader();
        var requests = new[] { new MftRecordReadRequest(20, 1), new MftRecordReadRequest(21, 1) };

        var failure = Assert.ThrowsExactly<InvalidOperationException>(
            () => reader.ReadContent(requests, (_, _, _) => answered++, CancellationToken.None));

        Assert.AreEqual("The requests do not all ask one known kind", failure.Message);
        Assert.AreEqual(0, answered, "nothing is answered from an array the call refused");
    }

    [TestMethod]
    public void Read_NativeCallWithNoRequests_AnswersNothingAndReadsNothing()
    {
        var path = WriteDump(1024, 64, Files(64, 32));
        var native = MFTLibNative.Hooks._readMftInlineContent;
        MftInlineReadResult emptyResult = default;
        var emptyCallMade = false;
        MFTLibNative.Hooks._readMftInlineContent = (reader, ref call, out result) =>
        {
            if (!emptyCallMade)
            {
                emptyCallMade = true;
                var empty = call with { RequestCount = 0, StartIndex = 0, SalvageEnd = 0 };
                native(reader, ref empty, out emptyResult);
            }

            native(reader, ref call, out result);
        };

        var answers = InlineContentDump.Read(path, CancellationToken.None, (20, 1)).Answers;

        Assert.AreEqual(InlineContentOutcome.Returned, answers[0].Outcome);
        Assert.AreEqual(0u, emptyResult.Failed);
        Assert.AreEqual(0UL, emptyResult.NextRequest, "there is no request to answer");
        Assert.AreEqual(0UL, emptyResult.ReadCalls, "an empty array reads nothing");
        Assert.AreEqual(0UL, emptyResult.BytesUsed);
    }

    static unsafe void SetKinds(IntPtr requests, uint firstKind, uint secondKind)
    {
        var typed = (MftInlineRequest*)requests;
        typed[0].Kind = (MftInlineKind)firstKind;
        typed[1].Kind = (MftInlineKind)secondKind;
    }
}
