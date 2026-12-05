using MFTLib.Index;

namespace MFTLib;

/// <summary>
///     Reads inline content in this process through <see cref="IVolumeAccess" />, for a caller that can already open
///     the volume.
/// </summary>
sealed class VolumeInlineContentReader(IVolumeAccess volumeAccess) : IInlineContentReader
{
    public Task ReadAsync(VolumeKey volume, ulong volumeSerial, ReadOnlyMemory<MftRecordReadRequest> requests,
        MftRecordReadSink sink, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        try
        {
            volumeAccess.ReadInlineContent(volume, volumeSerial, requests, sink, cancellationToken);
            return Task.CompletedTask;
        }
        catch (Exception failure)
        {
            return Task.FromException(failure);
        }
    }
}
