using System.Runtime.InteropServices;

namespace MFTLib.NativeInterop;

/// <summary>
///     What one native inline-content read did: how far it got, the buffer it filled, whether it was cancelled
///     or could not run, and its I/O counters. Blittable.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
unsafe struct MftInlineReadResult
{
    public ulong NextRequest; // the first request not yet answered; the request count when the read finished
    public ulong BytesUsed;
    public ulong ReadCalls;
    public ulong BytesRead;

    /// <summary>Zero, or the request index below which the next call must reread single records; hand it back.</summary>
    public ulong SalvageEnd;

    public uint Cancelled;
    public uint Failed; // 1 when the call could not run; ErrorMessage says why
    public fixed ushort ErrorMessageUnits[NativeMessageText.UnitCount];

    public string ErrorMessage =>
        NativeMessageText.Read(MemoryMarshal.CreateReadOnlySpan(ref ErrorMessageUnits[0], NativeMessageText.UnitCount));
}
