using System.Runtime.Versioning;
using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>One by-id open through a volume reference of its own, closed again before the stream is returned.</summary>
static class ByIdOpens
{
    [SupportedOSPlatform("windows")]
    internal static FileStream Open(string anyPathOnVolume, uint recordNumber, ushort sequenceNumber,
        ulong expectedVolumeSerial, FileEntry.ByIdOpenMode mode)
    {
        using var reference = new VolumeReference();
        var handle = WindowsFileById.Open(new ByIdVolume(reference, anyPathOnVolume, expectedVolumeSerial),
            recordNumber, sequenceNumber, mode);
        return WindowsFileById.AsStream(handle, mode.Access, mode.Options);
    }
}
