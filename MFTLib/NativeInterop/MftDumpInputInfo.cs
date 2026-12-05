using System.Runtime.InteropServices;

namespace MFTLib.NativeInterop;

/// <summary>
///     What the native open of a dump found. <see cref="ErrorMessage" /> is empty exactly when the
///     open returned an input. Blittable, so the open is a generated <c>LibraryImport</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
unsafe struct MftDumpInputInfo
{
    public ulong LengthBytes;
    public uint RecordSize;
    public uint InvalidInput; // 1 when the file opened but its content was rejected
    public fixed ushort ErrorMessageUnits[NativeMessageText.UnitCount];

    public string ErrorMessage =>
        NativeMessageText.Read(MemoryMarshal.CreateReadOnlySpan(ref ErrorMessageUnits[0], NativeMessageText.UnitCount));
}
