using System.Globalization;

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

    /// <summary>The running boot; never zero, which marks a block that is not open.</summary>
    internal static ulong Current { get; } = Read();

    /// <summary>Whether a stored mark names a boot other than the running one, so the block it marks cannot be trusted.</summary>
    internal static bool IsLeftOpenByAnotherBoot(ulong storedMark) =>
        storedMark != 0 && (storedMark == Unknown || storedMark != Current);

    static ulong Read()
    {
        if (OperatingSystem.IsWindows())
        {
            return *(uint*)WindowsBootIdAddress + 1UL;
        }

        return OperatingSystem.IsLinux() && File.Exists(LinuxBootIdPath)
            ? FromLinuxText(File.ReadAllText(LinuxBootIdPath))
            : Unknown;
    }

    /// <summary>Folds the kernel's random boot identifier to 64 bits, or reports the boot as unknown when it is not one.</summary>
    internal static ulong FromLinuxText(string text)
    {
        if (!Guid.TryParse(text.Trim(), CultureInfo.InvariantCulture, out var identifier))
        {
            return Unknown;
        }

        Span<byte> bytes = stackalloc byte[16];
        identifier.TryWriteBytes(bytes);
        // The low bit is set so the fold can never be zero.
        return (BitConverter.ToUInt64(bytes) ^ BitConverter.ToUInt64(bytes[8..])) | 1;
    }
}
