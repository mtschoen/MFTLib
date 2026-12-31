using System.Runtime.InteropServices;

namespace MFTLib.NativeInterop;

/// <summary>
///     Mirrors the packed 28-byte MftInlineRequest. The caller supplies the file reference;
///     the reader returns the outcome and the location of resident bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
struct MftInlineRequest
{
    public ulong RecordNumber;
    public uint ExpectedSequenceNumber;
    public uint Outcome; // MftInlineOutcome: the InlineContentOutcome order
    public ulong ContentOffset;
    public uint ContentLength;
}
