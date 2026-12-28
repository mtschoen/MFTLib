using System.Runtime.CompilerServices;
using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     One volume's live watch on its own broker pipe. Reading it decodes the host's frames one at a
///     time straight off the pipe, with no queue between them, so a volume that is not being read
///     holds back only its own pipe. The index reads it from one pump and disposes it once.
/// </summary>
sealed class BrokerWatchChannel(BrokerVolumeChannel channel) : IIndexVolumeWatch
{
    /// <summary>
    ///     Yields the volume's batches, catch-up samples and its caught-up marker. The host's <c>Error</c> frame throws
    ///     <see cref="VolumeWatchFaultException" />; a stall report, an end of the pipe, a failed read
    ///     or a frame that has no place in a watch throws <see cref="BrokerChannelLostException" />.
    ///     Cancelling <paramref name="cancellationToken" /> ends a pending read without disposing
    ///     the channel.
    /// </summary>
    public async IAsyncEnumerable<WatchStreamItem> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var volume = channel.Volume;
        while (true)
        {
            var frame = await channel.ReadAsync(cancellationToken).ConfigureAwait(false)
                        ?? throw new BrokerChannelLostException(volume.Letter,
                            $"Volume {volume} watch channel was closed by the broker.");
            switch (frame)
            {
                case HeartbeatFrame:
                    break;

                case JournalBatchFrame batch:
                    yield return new JournalBatch(batch.Entries, batch.Cursor, batch.FileNames);
                    break;

                case WatchCatchUpProgressFrame progress:
                    yield return new VolumeCatchUpProgress(progress.Fraction);
                    break;

                case CaughtUpFrame:
                    yield return new VolumeCaughtUp();
                    break;

                case ErrorFrame error:
                    throw new VolumeWatchFaultException(error.Message);

                default:
                    throw new BrokerChannelLostException(volume.Letter,
                        $"Volume {volume} watch channel sent {frame.Kind}, which a watch does not carry.");
            }
        }
    }

    /// <summary>Closes the pipe, which the host reads as the end of the watch.</summary>
    public ValueTask DisposeAsync() => channel.DisposeAsync();
}
