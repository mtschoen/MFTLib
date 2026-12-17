using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MFTLib.Index;

static class CacheDirectoryProtection
{
    internal static DirectoryInfo EnsureCreated(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var info = new DirectoryInfo(path);
        if (OperatingSystem.IsWindows())
        {
            return EnsureWindowsAccessControl(info);
        }

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (!info.Exists)
        {
            return Directory.CreateDirectory(path, ownerOnly);
        }

        if (File.GetUnixFileMode(path) != ownerOnly)
        {
            File.SetUnixFileMode(path, ownerOnly);
        }

        return info;
    }

    [SupportedOSPlatform("windows")]
    static DirectoryInfo EnsureWindowsAccessControl(DirectoryInfo info)
    {
        if (!info.Exists)
        {
            // One call, so Windows attaches the descriptor as the directory comes into being.
            // Creating first and securing second leaves a window in which the directory carries
            // the parent's inherited entries, and a handle opened inside that window keeps the
            // access it was granted long after the descriptor is replaced.
            return BuildProtectedSecurity().CreateDirectory(info.FullName);
        }

        info.SetAccessControl(BuildProtectedSecurity());
        return info;
    }

    [SupportedOSPlatform("windows")]
    static DirectorySecurity BuildProtectedSecurity()
    {
        var security = new DirectorySecurity();

        // Protected and not inherited: an Administrators or Users entry from the parent would
        // otherwise let any local administrator read the whole volume's file metadata.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var identity in OwnerAndSystem())
        {
            security.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
        }

        return security;
    }

    [SupportedOSPlatform("windows")]
    static IEnumerable<IdentityReference> OwnerAndSystem()
    {
        yield return new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null);
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not null)
        {
            yield return identity.User;
        }
    }
}
