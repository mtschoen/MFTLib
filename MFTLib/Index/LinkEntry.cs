using System.Runtime.InteropServices;

namespace MFTLib.Index;

/// <summary>
///     The 16-byte companion of one link row: which file the row is a name of, how often the row's slot has been
///     reused, and the next entry. See <c>docs/index-format.md</c>, "Link region".
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = Bytes)]
struct LinkEntry
{
    /// <summary>Size, in bytes, of one entry.</summary>
    internal const int Bytes = 16;

    /// <summary>The MFT record number of the file; kept after the row is removed, so a handle to it still names its file.</summary>
    [FieldOffset(0)] public uint FileRecordNumber;

    /// <summary>
    ///     How many times the slot has been given to a new link. A handle remembers the value it was minted with, so it
    ///     never resolves to a later occupant.
    /// </summary>
    [FieldOffset(4)] public uint ReuseCounter;

    /// <summary>The row index of the next link row in the same bucket, or of the next free link row once this one is removed; zero ends the chain.</summary>
    [FieldOffset(8)] public uint Next;

    [FieldOffset(12)] public ushort FileSequenceNumber;

    /// <summary>Reserved; written as zero.</summary>
    [FieldOffset(14)] public ushort Reserved;
}
