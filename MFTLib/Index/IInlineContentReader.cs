namespace MFTLib.Index;

/// <summary>One record to read: which record, and which incarnation the caller holds.</summary>
/// <param name="RecordNumber">The MFT record number of the file's base record.</param>
/// <param name="SequenceNumber">The sequence number of the file incarnation the caller expects.</param>
readonly record struct MftRecordReadRequest(long RecordNumber, ushort SequenceNumber);

/// <summary>
///     Receives the answer for one request. <paramref name="requestIndex" /> is the request's index within the request
///     memory handed to that reader call, never a position in a caller's own list. <paramref name="bytes" /> is valid
///     only during the call and is empty unless <paramref name="outcome" /> is <see cref="InlineContentOutcome.Returned" />.
/// </summary>
delegate void MftRecordReadSink(int requestIndex, InlineContentOutcome outcome, ReadOnlySpan<byte> bytes);

/// <summary>
///     Reads the resident <c>$DATA</c> of specific MFT records of one volume. A local volume source, a dump block and
///     a broker source (through its broker's volume channels) implement this;
///     <see cref="FileIndex.ReadInlineContentAsync" /> is its only caller.
/// </summary>
interface IInlineContentReader
{
    /// <summary>
    ///     Answers every request exactly once through <paramref name="sink" />, serially and in unspecified order,
    ///     including requests past the end of the MFT. The completed task means every request was answered.
    ///     The read may execute and complete synchronously on the invoking thread.
    /// </summary>
    /// <param name="volume">The volume whose MFT holds the records.</param>
    /// <param name="volumeSerial">The full serial the scanned block records; zero for a dump.</param>
    /// <param name="requests">The requests, ascending by <see cref="MftRecordReadRequest.RecordNumber" />.</param>
    /// <param name="sink">Receives each answer. An exception it throws stops the read and faults the task with it.</param>
    /// <param name="cancellationToken">Stops the read; awaiting the task then throws <see cref="OperationCanceledException" />.</param>
    /// <exception cref="IOException">The volume or dump could not be opened or read.</exception>
    Task ReadAsync(VolumeKey volume, ulong volumeSerial, ReadOnlyMemory<MftRecordReadRequest> requests,
        MftRecordReadSink sink, CancellationToken cancellationToken);
}
