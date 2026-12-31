using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.NativeInterop;

namespace MFTLib;

/// <summary>
///     A native reader of specific MFT records, opened on a volume handle or an opened dump. It borrows what it
///     was opened on, so the owner disposes it first. One thread uses it at a time.
/// </summary>
sealed unsafe class NativeMftRecordReader : IDisposable
{
    /// <summary>
    ///     The bytes one native call can place; at least the native minimum. Both kinds of read share this buffer:
    ///     the bytes are file content on one path and a parent reference and name on the other.
    /// </summary>
    const int ContentBufferBytes = 4 * 1024 * 1024;

    /// <summary>The requests handed to the native reader at once, which bounds how far it coalesces.</summary>
    internal const int BatchRequests = 65536;

    readonly MftInlineReaderHandle _handle;

    NativeMftRecordReader(MftInlineReaderHandle handle, MftInlineReaderInfo info)
    {
        _handle = handle;
        TotalRecords = info.TotalRecords;
    }

    /// <summary>How many records the MFT holds; a record at or past this number is superseded.</summary>
    internal ulong TotalRecords { get; }

    /// <summary>The reads of MFT bytes the native reader has issued so far, summed over this reader's native calls.</summary>
    internal long NativeReadCalls { get; private set; }

    /// <summary>The MFT bytes those reads covered, which exceeds the bytes of the records asked for by the coalescing gaps.</summary>
    internal long NativeBytesRead { get; private set; }

    /// <summary>Opens a reader on an NTFS volume or image handle, which must stay open until this is disposed.</summary>
    /// <exception cref="IOException">The handle is not a readable NTFS volume; the message says why.</exception>
    internal static NativeMftRecordReader Open(SafeHandle volumeHandle)
    {
        MFTLibNative.EnsureCompatibleNativeAbi();
        return Finish(MFTLibNative.OpenMftInlineReader(volumeHandle, out var info), info);
    }

    /// <summary>
    ///     Opens a reader that asks the mounted file system for each record, so its answers include changes NTFS has not
    ///     written to disk. The volume handle must stay open until this is disposed.
    /// </summary>
    /// <exception cref="IOException">The handle is not a mounted NTFS volume; the message says why.</exception>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static NativeMftRecordReader OpenMounted(SafeHandle volumeHandle)
    {
        MFTLibNative.EnsureCompatibleNativeAbi();
        return Finish(MFTLibNative.OpenMftFileRecordReader(volumeHandle, out var info), info);
    }

    /// <summary>Opens a reader on an opened dump, which must stay open until this is disposed.</summary>
    /// <exception cref="IOException">The native open failed; the message says why.</exception>
    internal static NativeMftRecordReader Open(MftDumpInputHandle dumpInput)
    {
        MFTLibNative.EnsureCompatibleNativeAbi();
        return Finish(MFTLibNative.OpenMftDumpInlineReader(dumpInput, out var info), info);
    }

    static NativeMftRecordReader Finish(MftInlineReaderHandle handle, MftInlineReaderInfo info)
    {
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new IOException(info.ErrorMessage);
        }

        return new NativeMftRecordReader(handle, info);
    }

    /// <summary>
    ///     Answers every request exactly once through <paramref name="sink" />, serially on the calling thread.
    ///     The requests go to the native reader in batches of <see cref="BatchRequests" /> sharing one content
    ///     buffer. A native call makes at most one group read plus a bounded number of single-record rereads of
    ///     records a short or failed group read did not deliver, and reports the salvage cursor this reader hands
    ///     back so the next call rereads instead of repeating the group read. A batch is answered across one call
    ///     per group (and more when content fills the buffer or a failed group needs many rereads), and the answers
    ///     of each completed call reach the sink before the next read starts.
    /// </summary>
    /// <param name="requests">The requests, ascending by record number.</param>
    /// <param name="sink">Receives each answer; an exception it throws propagates and stops the read.</param>
    /// <param name="cancellationToken">Stops the read between native reads and, through the control block, inside one.</param>
    /// <exception cref="OperationCanceledException">The token stopped the read.</exception>
    /// <exception cref="InvalidOperationException">The native read failed or answered inconsistently.</exception>
    internal void ReadContent(ReadOnlySpan<MftRecordReadRequest> requests, MftRecordReadSink sink,
        CancellationToken cancellationToken) => Read(requests, MftInlineKind.Content, sink, cancellationToken);

    /// <summary>
    ///     Answers every request exactly once, as <see cref="ReadContent(ReadOnlySpan{MftRecordReadRequest}, MftRecordReadSink, CancellationToken)" />
    ///     does, with the name and parent a scan gives each file instead of its content: a returned answer is the
    ///     8-byte parent file reference followed by the name's UTF-16 units.
    /// </summary>
    internal void ReadFileNames(ReadOnlySpan<MftRecordReadRequest> requests, MftRecordReadSink sink,
        CancellationToken cancellationToken) => Read(requests, MftInlineKind.FileName, sink, cancellationToken);

    void Read(ReadOnlySpan<MftRecordReadRequest> requests, MftInlineKind kind, MftRecordReadSink sink,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
        using var control = new NativeParseControlScope(cancellationToken);
        var state = new ReadState(Math.Min(requests.Length, BatchRequests), kind, control.Address, sink, cancellationToken);
        var batchStart = 0;
        while (batchStart < requests.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slice = requests.Slice(batchStart, Math.Min(BatchRequests, requests.Length - batchStart));
            ReadBatch(slice, batchStart, state);
            batchStart += slice.Length;
        }
    }

    /// <summary>What one read reuses across its batches and native calls.</summary>
    sealed class ReadState(int batchLength, MftInlineKind kind, IntPtr control, MftRecordReadSink sink,
        CancellationToken cancellationToken)
    {
        internal MftInlineKind Kind { get; } = kind;

        internal byte[] Buffer { get; } = GC.AllocateUninitializedArray<byte>(ContentBufferBytes, pinned: true);

        internal MftInlineRequest[] Batch { get; } =
            GC.AllocateUninitializedArray<MftInlineRequest>(batchLength, pinned: true);

        internal IntPtr Control { get; } = control;

        internal MftRecordReadSink Sink { get; } = sink;

        internal CancellationToken CancellationToken { get; } = cancellationToken;
    }

    // batchStart is the index of the slice's first request within the requests the read was handed.
    void ReadBatch(ReadOnlySpan<MftRecordReadRequest> slice, int batchStart, ReadState state)
    {
        var filled = 0;
        foreach (var request in slice)
        {
            state.Batch[filled++] = new MftInlineRequest
            {
                RecordNumber = checked((ulong)request.RecordNumber),
                ExpectedSequenceNumber = request.SequenceNumber,
                Kind = state.Kind
            };
        }

        fixed (MftInlineRequest* requestAddress = state.Batch)
        fixed (byte* bufferAddress = state.Buffer)
        {
            var call = new MftInlineReadCall
            {
                Requests = (IntPtr)requestAddress,
                RequestCount = (ulong)slice.Length,
                Buffer = (IntPtr)bufferAddress,
                BufferLength = (ulong)state.Buffer.Length,
                Control = state.Control
            };
            var answered = 0;
            while (answered < slice.Length)
            {
                call.StartIndex = (ulong)answered;
                MFTLibNative.Hooks._readMftInlineContent(_handle, ref call, out var result);
                NativeReadCalls += (long)result.ReadCalls;
                NativeBytesRead += (long)result.BytesRead;
                if (result.Failed != 0)
                {
                    throw new InvalidOperationException(result.ErrorMessage);
                }

                if (result.Cancelled != 0)
                {
                    throw new OperationCanceledException(state.CancellationToken);
                }

                if (result.NextRequest <= (ulong)answered || result.NextRequest > (ulong)slice.Length ||
                    result.BytesUsed > (ulong)state.Buffer.Length)
                {
                    throw new InvalidOperationException("The native inline content read made no consistent progress.");
                }

                var next = (int)result.NextRequest;
                Deliver(batchStart, state, answered, next, result.BytesUsed);
                answered = next;
                call.SalvageEnd = result.SalvageEnd;
            }
        }
    }

    // Hands the answers of one native call, slice indices answered up to next, to the sink. A slice index already
    // counts the native continuation, so the sink gets batchStart plus it, once.
    static void Deliver(int batchStart, ReadState state, int answered, int next, ulong bytesUsed)
    {
        for (var index = answered; index < next; index++)
        {
            if ((index - answered) % QueryCancellation.Interval == 0)
            {
                state.CancellationToken.ThrowIfCancellationRequested();
            }

            var answer = state.Batch[index];
            var outcome = Outcome(answer.Outcome);
            state.Sink(batchStart + index, outcome, ContentOf(answer, outcome, bytesUsed, state.Buffer));
        }
    }

    static InlineContentOutcome Outcome(uint native)
    {
        var outcome = (InlineContentOutcome)native;
        return Enum.IsDefined(outcome)
            ? outcome
            : throw new InvalidOperationException($"The native inline content read returned outcome {native}.");
    }

    /// <summary>The answer's bytes in the shared buffer: file content or a parent reference and name, by read kind.</summary>
    static ReadOnlySpan<byte> ContentOf(MftInlineRequest answer, InlineContentOutcome outcome, ulong bytesUsed,
        byte[] buffer)
    {
        if (outcome != InlineContentOutcome.Returned)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        if (answer.ContentOffset > bytesUsed || answer.ContentLength > bytesUsed - answer.ContentOffset)
        {
            throw new InvalidOperationException("The native inline content lies outside its buffer.");
        }

        return buffer.AsSpan((int)answer.ContentOffset, (int)answer.ContentLength);
    }

    public void Dispose() => _handle.Dispose();
}
