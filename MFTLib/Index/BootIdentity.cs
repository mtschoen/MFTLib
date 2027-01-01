using System.Globalization;
using System.Text;
using MFTLib.NativeInterop;

namespace MFTLib.Index;

/// <summary>
///     Names the running boot of the operating system. A block a watch is changing carries it
///     (<see cref="BlockHeader.OpenBootIdentity" />), so a block left open by another boot is recognized: a power loss
///     can persist its pages out of order, where a killed process cannot.
/// </summary>
static unsafe class BootIdentity
{
    /// <summary>The mark of a boot that could not be named. It never matches, so a block that carries it is rejected.</summary>
    internal const ulong Unknown = ulong.MaxValue;

    /// <summary>
    ///     <c>KUSER_SHARED_DATA.BootId</c>, "incremented for each boot attempt by the OS loader". The page is mapped
    ///     read-only at this address in every process.
    ///     https://learn.microsoft.com/windows-hardware/drivers/ddi/ntddk/ns-ntddk-kuser_shared_data
    /// </summary>
    const nuint WindowsBootIdAddress = 0x7FFE0000 + 0x2C4;

    const string LinuxBootIdPath = "/proc/sys/kernel/random/boot_id";

    internal delegate int ReadSysctlByName(byte* name, byte* oldBuffer, nuint* oldLength, byte* newBuffer, nuint newLength);

    /// <summary>The running boot; never zero, which marks a block that is not open.</summary>
    internal static ulong Current { get; } = Read(
        OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(),
        static () => *(uint*)WindowsBootIdAddress + 1UL, ReadLinux, Libc.SysctlByName);

    /// <summary>Whether a stored mark names a boot other than the running one, so the block it marks cannot be trusted.</summary>
    internal static bool IsLeftOpenByAnotherBoot(ulong storedMark) =>
        storedMark != 0 && (storedMark == Unknown || storedMark != Current);

    internal static ulong Read(bool isWindows, bool isLinux, bool isMacOs, Func<ulong> readWindows, Func<ulong> readLinux,
        ReadSysctlByName readMacOsSysctl)
    {
        if (isWindows)
        {
            return readWindows();
        }

        if (isLinux)
        {
            return readLinux();
        }

        return isMacOs ? ReadMacOs(readMacOsSysctl) : Unknown;
    }

    static ulong ReadLinux() =>
        File.Exists(LinuxBootIdPath) ? FromBootUuidText(File.ReadAllText(LinuxBootIdPath)) : Unknown;

    internal static ulong ReadMacOs(ReadSysctlByName sysctlByName)
    {
        Span<byte> buffer = stackalloc byte[64];
        var length = (nuint)buffer.Length;
        fixed (byte* name = "kern.bootsessionuuid\0"u8)
        fixed (byte* destination = buffer)
        {
            if (sysctlByName(name, destination, &length, null, 0) != 0 || length == 0 || length > (nuint)buffer.Length)
            {
                return Unknown;
            }
        }

        return FromBootUuidText(Encoding.ASCII.GetString(buffer[..(int)length].TrimEnd((byte)0)));
    }

    /// <summary>Folds the kernel's random boot identifier to 64 bits, or reports the boot as unknown when it is not one.</summary>
    internal static ulong FromBootUuidText(string text)
    {
        if (!Guid.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var identifier))
        {
            return Unknown;
        }

        Span<byte> bytes = stackalloc byte[16];
        identifier.TryWriteBytes(bytes);
        // The low bit is set so the fold can never be zero.
        var folded = (BitConverter.ToUInt64(bytes) ^ BitConverter.ToUInt64(bytes[8..])) | 1;
        return folded == Unknown ? Unknown ^ 2 : folded;
    }
}
