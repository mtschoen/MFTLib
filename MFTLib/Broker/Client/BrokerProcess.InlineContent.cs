using MFTLib.Index;

namespace MFTLib;

/// <summary>Reads the resident content of specific records of one volume through its own channels.</summary>
sealed partial class BrokerProcess
{
    /// <summary>
    ///     Reads the requested records on volume channels, one channel per chunk of at most
    ///     <see cref="BrokerProtocol.MaximumInlineContentRequestsPerFrame" /> requests, so each request frame stays
    ///     under the frame limit. Chunks run one after another in request order, so the sink is called serially.
    ///     On success every request is answered exactly once. Each chunk's channel opens and checks the volume before that
    ///     chunk's first answer, so a failure of a later chunk ends the read after the earlier chunks' answers.
    /// </summary>
    /// <param name="volume">The volume whose MFT holds the records.</param>
    /// <param name="expectedVolumeSerial">The serial of the volume the index block represents.</param>
    /// <param name="requests">The requests, ascending by record number.</param>
    /// <param name="sink">
    ///     Receives each answer with the request's index within <paramref name="requests" />; its content is valid only
    ///     during the call. An exception it throws stops the read.
    /// </param>
    /// <param name="cancellationToken">Closes the channel of the chunk in flight.</param>
    /// <exception cref="InvalidOperationException">The broker reported the read failed.</exception>
    /// <exception cref="BrokerChannelLostException">A channel or the process was lost, a channel answered inconsistently, or the host reported a stall.</exception>
    /// <exception cref="TimeoutException">The broker did not answer the channel open within the reply timeout.</exception>
    internal async Task ReadInlineContentAsync(VolumeKey volume, ulong expectedVolumeSerial,
        ReadOnlyMemory<MftRecordReadRequest> requests, MftRecordReadSink sink, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sink);
        volume = volume.Validated();
        var requestsPerChunk = Hooks.InlineContentRequestsPerChunk;
        var chunkStart = 0;
        while (chunkStart < requests.Length)
        {
            var chunk = requests.Slice(chunkStart, Math.Min(requestsPerChunk, requests.Length - chunkStart));
            await ReadInlineContentChunkAsync(volume, expectedVolumeSerial, chunk, chunkStart, sink, cancellationToken)
                .ConfigureAwait(false);
            chunkStart += chunk.Length;
        }
    }

    // The host answers each request by its index within the chunk's request frame; the sink gets that index plus
    // chunkStart, the chunk's place within the requests of the whole read.
    async Task ReadInlineContentChunkAsync(VolumeKey volume, ulong expectedVolumeSerial,
        ReadOnlyMemory<MftRecordReadRequest> chunk, int chunkStart, MftRecordReadSink sink,
        CancellationToken cancellationToken)
    {
        var channel = await OpenChannelAsync(volume,
            BrokerFrame.ReadInlineContent(chunk, expectedVolumeSerial),
            cancellationToken).ConfigureAwait(false);
        await using var ownedChannel = channel.ConfigureAwait(false);
        var frames = new BrokerChannelFrames(channel, "inline content");
        var unanswered = new UnansweredRequests(chunk.Length);

        while (true)
        {
            var frame = await frames.ReadAsync("InlineContentBatch or InlineContentCompleted", cancellationToken)
                .ConfigureAwait(false);
            switch (frame.Kind)
            {
                case BrokerFrameKind.InlineContentBatch:
                    DeliverInlineContentBatch(channel, frame, unanswered, chunkStart, sink, cancellationToken);
                    break;

                case BrokerFrameKind.InlineContentCompleted:
                    if (unanswered.Remaining != 0)
                    {
                        throw new BrokerChannelLostException(volume,
                            $"Volume {volume} inline content channel completed with {unanswered.Remaining} requests unanswered.");
                    }

                    await frames.ReadClosureAsync(frame, cancellationToken).ConfigureAwait(false);
                    return;

                default:
                    throw frames.OutOfOrder(frame, "InlineContentBatch or InlineContentCompleted");
            }
        }
    }

    // Hands one batch's answers to the sink, serially. An index outside the chunk, or one already answered, is a
    // channel that answered inconsistently; it fails before reaching the sink, after the batch's earlier answers did.
    static void DeliverInlineContentBatch(BrokerVolumeChannel channel, BrokerFrame frame,
        UnansweredRequests unanswered, int chunkStart, MftRecordReadSink sink, CancellationToken cancellationToken)
    {
        var content = frame.InlineContent.Span;
        var delivered = 0;
        foreach (var answer in frame.InlineContentAnswers)
        {
            if (delivered++ % QueryCancellation.Interval == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (unanswered.Answer(answer.RequestIndex) is { } inconsistency)
            {
                throw new BrokerChannelLostException(channel.Volume,
                    $"Volume {channel.Volume} inline content channel answered request index {answer.RequestIndex} {inconsistency}.");
            }

            sink(chunkStart + answer.RequestIndex, answer.Outcome, content.Slice(answer.Offset, answer.Length));
        }
    }

    /// <summary>
    ///     The requests of one chunk not yet answered: one bit per request index, all clear at the start, and how many
    ///     remain. Answers may arrive in any order; each index is answered once.
    /// </summary>
    sealed class UnansweredRequests(int length)
    {
        readonly int _length = length;
        readonly ulong[] _answered = new ulong[(length + 63) / 64];

        /// <summary>How many requests of the chunk have not been answered.</summary>
        public int Remaining { get; private set; } = length;

        /// <summary>Marks a request answered; returns why the index cannot be answered, or null when it was.</summary>
        public string? Answer(int requestIndex)
        {
            if (requestIndex < 0 || requestIndex >= _length)
            {
                return $"outside its {_length} requests";
            }

            var word = requestIndex >> 6;
            var bit = 1UL << (requestIndex & 63);
            if ((_answered[word] & bit) != 0)
            {
                return "twice";
            }

            _answered[word] |= bit;
            Remaining--;
            return null;
        }
    }
}
