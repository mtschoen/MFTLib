using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Asserts that this process no longer holds a block file open. The question is the same on
///     every platform and the only reliable answer differs: Linux and macOS read the process's own
///     descriptor table, Windows asks the operating system for an exclusive handle, which the
///     live mapping's <see cref="FileShare.ReadWrite" /> handle refuses. A file that does not exist
///     is not held.
/// </summary>
public static partial class BlockFileHoldAssertions
{
    /// <summary>Asserts that this process holds no open handle to the block file.</summary>
    /// <param name="blockPath">The block file to probe.</param>
    public static void AssertNotHeld(string blockPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(blockPath);
        Assert.IsFalse(IsHeldByThisProcess(blockPath),
            $"{blockPath} is still open after everything that owns it was disposed");
    }

    static bool IsHeldByThisProcess(string blockPath)
    {
        return OperatingSystem.IsWindows()
            ? !CanOpenExclusively(blockPath)
            : AppearsInProcessDescriptorTable(blockPath);
    }

    static bool CanOpenExclusively(string blockPath)
    {
        if (!File.Exists(blockPath))
        {
            return true;
        }

        try
        {
            using var probe = new FileStream(blockPath, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    static bool AppearsInProcessDescriptorTable(string blockPath)
    {
        var target = Path.GetFullPath(blockPath);
        var descriptorDirectory = OperatingSystem.IsMacOS() ? "/dev/fd" : "/proc/self/fd";
        foreach (var descriptor in Directory.EnumerateFileSystemEntries(descriptorDirectory))
        {
            string? resolved;
            try
            {
                resolved = OperatingSystem.IsMacOS()
                    ? MacOsDescriptorPath(int.Parse(Path.GetFileName(descriptor), CultureInfo.InvariantCulture))
                    : File.ResolveLinkTarget(descriptor, returnFinalTarget: false)?.FullName;
            }
            catch (IOException)
            {
                // The descriptor closed between the listing and the resolve. Nothing to report.
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (string.Equals(resolved, target, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // <sys/proc_info.h>: the flavor and the layout of struct vnode_fdinfowithpath, whose last member is char[1024].
    const int DescriptorVnodePathInfo = 2;
    const int VnodePathInfoBytes = 1200;
    const int VnodePathOffset = 176;

    // The entries of /dev/fd are not links, so the path comes from libproc. Null when the descriptor is not a file
    // or closed since the listing.
    static unsafe string? MacOsDescriptorPath(int descriptor)
    {
        var information = stackalloc byte[VnodePathInfoBytes];
        var written = GetDescriptorInformation(Environment.ProcessId, descriptor, DescriptorVnodePathInfo,
            information, VnodePathInfoBytes);
        return written == VnodePathInfoBytes
            ? Marshal.PtrToStringUTF8((IntPtr)(information + VnodePathOffset))
            : null;
    }

    [LibraryImport("libproc", EntryPoint = "proc_pidfdinfo")]
    private static unsafe partial int GetDescriptorInformation(int processId, int descriptor, int flavor,
        byte* buffer, int bufferBytes);
}
