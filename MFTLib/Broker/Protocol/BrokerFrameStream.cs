using System.Buffers.Binary;

namespace MFTLib;

/// <summary>Reads whole frames off one broker pipe; the host and the client share it.</summary>
static class BrokerFrameStream
{
    // The limit on a frame's kind byte plus payload, enforced by the writer before a prefix is
    // emitted and by the reader before a buffer is allocated. The largest frame the library
    // itself produces is a full ReadInlineContent request: the client chunks requests by
    // BrokerProtocol.MaximumInlineContentRequestsPerFrame, so a chunk of exactly that many
    // (1,677,720 requests of 10 bytes after the kind byte, 8-byte serial and 4-byte count) is
    // 16,777,213 bytes before the length prefix. An InlineContentBatch closes before the next answer
    // would push its encoded answers (9 fixed bytes plus content each, not counting the 4-byte
    // count) past 1 MiB, and one answer is at most one MFT record. A watch batch from the native
    // source is one 64 KiB read; a wire entry (46 fixed bytes plus its UTF-16 name) is smaller than
    // the native USN_RECORD_V2 it was read from (60 fixed bytes plus the name, 8-byte aligned), so
    // such a JournalBatch is under 64 KiB plus its 21-byte header. A scan LinkBatch is bounded at 1 MiB before framing.
    // ArmAndScan carries a
    // length-prefixed UTF-16 section name, the include-freed and delete-on-close flags (one byte
    // each) and the 8-byte expected volume serial, far below the limit. Error and
    // Stalled text is cut to 32,768 units. A custom journal source's batch over the limit ends
    // that watch with an Error frame. 16 MiB also bounds a garbled prefix to a modest allocation.
    internal const int MaximumFrameLength = 1 << 24;

    /// <summary>
    ///     Returns the next frame, or null on a clean EOF before any byte of a frame. A pipe that
    ///     ends inside a frame throws <see cref="EndOfStreamException" />; a length prefix or payload
    ///     no frame can have throws <see cref="InvalidDataException" />. <paramref name="frameStarted" />
    ///     runs once the frame's first byte has been read, before the frame is complete.
    /// </summary>
    internal static async Task<BrokerFrame?> ReadFrameAsync(Stream stream, string channelTag,
        CancellationToken cancellationToken, Action? frameStarted = null)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, cancellationToken, frameStarted).ConfigureAwait(false))
        {
            return null;
        }

        var totalLength = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (totalLength < 1)
        {
            throw new InvalidDataException($"Broker frame length {totalLength} is too short for a kind byte");
        }

        // Checked before the frame buffer is allocated, so a garbled prefix is malformed data
        // rather than an overflowed size or an exhausted heap.
        if (totalLength > MaximumFrameLength)
        {
            throw new InvalidDataException(
                $"Broker frame length {totalLength} exceeds the {MaximumFrameLength}-byte maximum");
        }

        var frameBytes = new byte[4 + totalLength];
        header.CopyTo(frameBytes.AsMemory());
        if (!await ReadExactAsync(stream, frameBytes.AsMemory(4, totalLength), cancellationToken).ConfigureAwait(false))
        {
            throw new EndOfStreamException("Truncated broker frame on pipe");
        }

        BrokerDiagnostics.LogFrame(channelTag, "read", frameBytes[4], totalLength);
        return BrokerProtocol.ReadFrame(frameBytes, out _);
    }

    // Fill buffer fully. Returns false on a clean EOF before any byte was read;
    // throws if the stream ends partway through (a corrupt/truncated frame).
    static async Task<bool> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken,
        Action? firstByteRead = null)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                if (read == 0)
                {
                    return false;
                }

                throw new EndOfStreamException("Truncated broker frame on pipe");
            }

            if (read == 0)
            {
                firstByteRead?.Invoke();
            }

            read += count;
        }

        return true;
    }
}
