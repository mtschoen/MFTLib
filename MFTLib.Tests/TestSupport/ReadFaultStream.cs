using MFTLibTestExtensions;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Wraps a stream so every read throws <paramref name="fault" />, the way a stream whose far side failed in a
///     way that is not end of stream does. Writes pass through, so the peer still sees what this side sends.
/// </summary>
sealed class ReadFaultStream(Stream inner, Exception fault) : DelegatingStream(inner)
{
    public override int Read(byte[] buffer, int offset, int count) => throw fault;

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        throw fault;
}
