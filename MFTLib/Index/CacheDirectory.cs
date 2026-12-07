using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace MFTLib.Index;

/// <summary>
///     Where blocks live and how that directory is protected. The cache holds whole-volume file
///     metadata, so the directory is created with an explicit access-control list: owner and
///     SYSTEM only, inheritance blocked so no Administrators or Users entry is inherited. On
///     platforms without access-control lists the equivalent is owner-only Unix permissions.
/// </summary>
public static partial class CacheDirectory
{
    /// <summary>
    ///     The files whose name this class wrote, restricted to the stems of <paramref name="selected" /> when it is
    ///     not null. Nothing is opened: a candidate's root is the volume its name carries, or the selected root whose
    ///     stem its name carries, and is null only for an unselected directory-shaped name. Enumeration never reads
    ///     that name's key page: the caller reads it later, after attempting the slot lock, whether or not the
    ///     attempt acquired it. A missing directory yields no candidates. A malformed file name is reported to
    ///     <paramref name="rejectedFile" /> as it is met, before any root filtering, and is not a candidate.
    /// </summary>
    static List<CacheCandidate> EnumerateCandidates(BlockStore store, string cacheDirectoryPath,
        Action<CachedBlockRejection>? rejectedFile, Dictionary<string, RootKey>? selected)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDirectoryPath);
        var candidates = new List<CacheCandidate>();
        if (!store.DirectoryExists(cacheDirectoryPath))
        {
            return candidates;
        }

        foreach (var file in store.EnumerateEntries(cacheDirectoryPath, "*" + BlockFileExtension))
        {
            if (!TryParseBlockFileName(Path.GetFileName(file.Path), out var parsed))
            {
                rejectedFile?.Invoke(new CachedBlockRejection(file.Path, "Invalid block filename."));
                continue;
            }

            RootKey? root = parsed.Volume;
            if (selected is not null)
            {
                if (!selected.TryGetValue(parsed.Stem, out var selectedRoot))
                {
                    continue;
                }

                root ??= selectedRoot;
            }

            candidates.Add(new CacheCandidate(parsed, file.Path, file.Length, file.LastWriteTimeUtc, root));
        }

        return candidates;
    }

    /// <summary>
    ///     Inspects selected cached blocks while holding each block's slot lock. A missing
    ///     directory returns an empty list. A lock that is held by another owner or cannot be opened or created
    ///     reports InUse without reading or validating block bytes (only an unselected directory-shaped name, which
    ///     carries just a hash, has its stored key read to identify it). Under a held lock, every directory-shaped
    ///     name, selected or not, has its stored key read to identify it, and a selected one falls back to its
    ///     selected root when that key cannot be read; an unreadable or rejected block then reports Invalid using
    ///     the reason the block failed validation. An unselected directory-shaped file whose stored key cannot be
    ///     read has no identity, so it is excluded from the list and reported only through
    ///     <paramref name="rejectedFile" />.
    ///     Inspection creates a persistent .lock sibling when absent, where it can, and never unlinks it.
    ///     The block is disposed before its lock is released, after the root name has been
    ///     copied into a managed string. Results describe inspection time, not a reservation.
    ///     Rejected filenames are silently excluded unless <paramref name="rejectedFile" /> is supplied.
    /// </summary>
    /// <param name="cacheDirectoryPath">The cache directory to inspect.</param>
    /// <param name="roots">
    ///     Root keys to include, or null for all. The default key is rejected. Filtering happens before any
    ///     lock attempt, so excluded blocks have no lock file opened or created.
    /// </param>
    /// <param name="rejectedFile">
    ///     Optional synchronous callback that receives the full path and a human-readable reason
    ///     for each rejected entry. It runs in two phases. A malformed file name ("Invalid block
    ///     filename.") is reported eagerly during the top-level block-file enumeration, before root
    ///     filtering and before any inspection or deletion lock, including for an empty selection;
    ///     such an entry is never opened, locked or deleted, and an exception from this report
    ///     propagates before any canonical work in this call. When <paramref name="roots" /> is
    ///     null, a hashed directory-shaped name is identified later, after its slot lock has been
    ///     attempted, by reading its stored key; when that key cannot be read or does not derive the
    ///     file name, the callback reports "Unreadable block root key." and the file is left in place.
    ///     That late report can follow other candidates already processed, a lock sibling may have
    ///     been created, and an exception from it propagates at that point rather than before
    ///     canonical work. An explicit root selection skips a hashed name that matches no selected
    ///     root before its lock or key is touched, so it never produces a late report. Ordering is
    ///     unspecified. Return promptly and do not mutate the directory during the call.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="cacheDirectoryPath" /> is null or empty, or <paramref name="roots" /> holds the default key.</exception>
    public static IReadOnlyList<CachedBlockStatus> InspectCached(
        string cacheDirectoryPath, IEnumerable<RootKey>? roots = null,
        Action<CachedBlockRejection>? rejectedFile = null) =>
        InspectCached(BlockStore.Files, cacheDirectoryPath, roots, rejectedFile);

    /// <summary>
    ///     <see cref="InspectCached(string, IEnumerable{RootKey}?, Action{CachedBlockRejection}?)" /> over the blocks
    ///     <paramref name="store" /> holds in <paramref name="cacheDirectoryPath" />.
    /// </summary>
    internal static IReadOnlyList<CachedBlockStatus> InspectCached(BlockStore store,
        string cacheDirectoryPath, IEnumerable<RootKey>? roots, Action<CachedBlockRejection>? rejectedFile)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDirectoryPath);
        var selected = SelectedRoots(roots);
        var statuses = new List<CachedBlockStatus>();
        foreach (var candidate in EnumerateCandidates(store, cacheDirectoryPath, rejectedFile, selected))
        {
            using var owner = store.TryAcquireOwner(candidate.Path);
            if (owner is null)
            {
                if (IdentifyContended(store, candidate, rejectedFile) is { } contended)
                {
                    statuses.Add(new CachedBlockStatus(contended, CachedBlockAvailability.InUse, null, null, null));
                }

                continue;
            }

            if (IdentifyHeld(store, candidate, rejectedFile) is { } file)
            {
                statuses.Add(InspectHeldFile(store, file));
            }
        }

        return statuses;
    }

    /// <summary>
    ///     Names a candidate whose slot lock this call could not acquire, whether another owner holds it or the lock
    ///     file could not be opened or created. A selected or volume-shaped candidate already has its root. An
    ///     unselected directory-shaped one has only a hash, so its key page is read to say which root it is; when that
    ///     cannot be read or does not derive the file name, the file is reported as rejected and null is returned,
    ///     since it has no identity to report.
    /// </summary>
    static CachedBlockFile? IdentifyContended(BlockStore store, CacheCandidate candidate,
        Action<CachedBlockRejection>? rejectedFile)
    {
        var root = candidate.Root ?? ReadStoredRoot(store, candidate);
        if (root is null)
        {
            rejectedFile?.Invoke(new CachedBlockRejection(candidate.Path, "Unreadable block root key."));
            return null;
        }

        return candidate.ToFile(root.Value);
    }

    /// <summary>
    ///     Names a candidate whose slot lock this call holds. A directory-shaped name takes its stored key when that
    ///     reads and derives the file name, else the selected root; a volume-shaped name is not read and takes its
    ///     volume. An unselected directory-shaped file with no readable key is reported as rejected and null is
    ///     returned.
    /// </summary>
    static CachedBlockFile? IdentifyHeld(BlockStore store, CacheCandidate candidate,
        Action<CachedBlockRejection>? rejectedFile)
    {
        var root = (candidate.Parsed.Volume is null ? ReadStoredRoot(store, candidate) : null) ?? candidate.Root;
        if (root is null)
        {
            rejectedFile?.Invoke(new CachedBlockRejection(candidate.Path, "Unreadable block root key."));
            return null;
        }

        return candidate.ToFile(root.Value);
    }

    static RootKey? ReadStoredRoot(BlockStore store, CacheCandidate candidate) =>
        BlockFile.TryReadStoredRootKey(store, candidate.Path, out var root) &&
        string.Equals(BlockFileName(root, candidate.Parsed.VolumeSerial), Path.GetFileName(candidate.Path),
            StringComparison.Ordinal)
            ? root
            : null;

    static CachedBlockStatus InspectHeldFile(BlockStore store, CachedBlockFile file)
    {
        using var block = BlockFile.OpenCanonical(store, file.Path, file.VolumeSerial, out var validation);
        if (block is null)
        {
            return new CachedBlockStatus(file, CachedBlockAvailability.Invalid, validation, null, null);
        }

        var producerKind = block.Header.ProducerKind;
        var rootDirectory = producerKind switch
        {
            ProducerKind.Mft => $"{file.Root}:\\",
            ProducerKind.Enumeration when block.Header.RowCount > 0 =>
                NamePool.ReadRowName(block, 0).ToString(),
            _ => null
        };
        return new CachedBlockStatus(file, CachedBlockAvailability.Available,
            validation, producerKind, rootDirectory)
        {
            CacheTag = block.Header.CacheTag,
            ScanShape = block.Header.ScanShape
        };
    }

    /// <summary>
    ///     Eagerly deletes selected canonical cached blocks under their non-blocking slot locks.
    ///     Missing directories return an empty list. A lock that is held by another owner or cannot be opened or
    ///     created reports InUse; deletion I/O and access failures report Failed with a reason, without stopping
    ///     other attempts. Lock files are created when needed, where possible, and never deleted. Block contents are
    ///     not validated. Under a held lock, every directory-shaped name, selected or not, has its stored key read
    ///     to identify it, and a selected one falls back to its selected root when that key cannot be read. Under
    ///     an unavailable lock, only an unselected directory-shaped name, which carries just a hash, has its stored
    ///     key read. An unselected directory-shaped file whose key cannot be read is left in place and has no result.
    ///     The returned results do not reserve a slot against later cache creation.
    ///     Filenames this class did not write are silently excluded.
    ///     Each returned result carries the deletion outcome and a failure reason when applicable.
    /// </summary>
    /// <param name="cacheDirectoryPath">The cache directory to clear.</param>
    /// <param name="roots">Root keys to include, or null for all. The default key is rejected.</param>
    /// <remarks>
    ///     Deleted includes an inventory entry already removed before this attempt. Directory-level
    ///     enumeration lists only files whose name this class wrote. Filtering precedes lock acquisition. Retired siblings,
    ///     unrelated names and subdirectories are not candidates.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="cacheDirectoryPath" /> is null or empty, or <paramref name="roots" /> holds the default key.</exception>
    public static IReadOnlyList<CachedBlockDeletionResult> DeleteCached(
        string cacheDirectoryPath, IEnumerable<RootKey>? roots = null)
        => DeleteCached(BlockStore.Files, cacheDirectoryPath, roots, null);

    /// <summary>
    ///     Eagerly deletes selected canonical cached blocks under their non-blocking slot locks.
    ///     Missing directories return an empty list. A lock that is held by another owner or cannot be opened or
    ///     created reports InUse; deletion I/O and access failures report Failed with a reason, without stopping
    ///     other attempts. Lock files are created when needed, where possible, and never deleted. Block contents are
    ///     not validated. Under a held lock, every directory-shaped name, selected or not, has its stored key read
    ///     to identify it, and a selected one falls back to its selected root when that key cannot be read. Under
    ///     an unavailable lock, only an unselected directory-shaped name, which carries just a hash, has its stored
    ///     key read. An unselected directory-shaped file whose key cannot be read is left in place and has no result.
    ///     The returned results do not reserve a slot against later cache creation.
    ///     Each returned result carries the deletion outcome and a failure reason when applicable.
    /// </summary>
    /// <param name="store">The store that holds the cache directory's blocks.</param>
    /// <param name="cacheDirectoryPath">The cache directory to clear.</param>
    /// <param name="roots">Root keys to include, or null for all. The default key is rejected.</param>
    /// <param name="rejectedFile">
    ///     Optional synchronous callback that receives the full path and a human-readable reason
    ///     for each rejected entry. It runs in two phases. A malformed file name ("Invalid block
    ///     filename.") is reported eagerly during the top-level block-file enumeration, before root
    ///     filtering and before any inspection or deletion lock, including for an empty selection;
    ///     such an entry is never opened, locked or deleted, and an exception from this report
    ///     propagates before any canonical work in this call. When <paramref name="roots" /> is
    ///     null, a hashed directory-shaped name is identified later, after its slot lock has been
    ///     attempted, by reading its stored key; when that key cannot be read or does not derive the
    ///     file name, the callback reports "Unreadable block root key." and the file is left in place.
    ///     That late report can follow other candidates already processed, a lock sibling may have
    ///     been created, and an exception from it propagates at that point rather than before
    ///     canonical work. An explicit root selection skips a hashed name that matches no selected
    ///     root before its lock or key is touched, so it never produces a late report. Ordering is
    ///     unspecified. Return promptly and do not mutate the directory during the call.
    /// </param>
    /// <remarks>
    ///     Deleted includes an inventory entry already removed before this attempt. Directory-level
    ///     enumeration lists only files whose name this class wrote. Filtering precedes lock acquisition. Retired siblings,
    ///     unrelated names and subdirectories are not candidates.
    /// </remarks>
    internal static IReadOnlyList<CachedBlockDeletionResult> DeleteCached(BlockStore store,
        string cacheDirectoryPath, IEnumerable<RootKey>? roots,
        Action<CachedBlockRejection>? rejectedFile)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheDirectoryPath);
        var selected = SelectedRoots(roots);
        var results = new List<CachedBlockDeletionResult>();
        foreach (var candidate in EnumerateCandidates(store, cacheDirectoryPath, rejectedFile, selected))
        {
            if (DeleteCachedCandidate(store, candidate, rejectedFile) is { } result)
            {
                results.Add(result);
            }
        }

        return results;
    }

    internal static readonly DeletionHooks Hooks = new();

    /// <summary>Process-global test hooks for cache directory deletion.</summary>
    internal sealed class DeletionHooks
    {
        /// <summary>Invoked with the owner lock held, before the store deletes the block.</summary>
        internal Action<string>? _beforeDelete;

        internal void ResetToDefaults() => _beforeDelete = null;
    }

    static CachedBlockDeletionResult? DeleteCachedCandidate(BlockStore store, CacheCandidate candidate,
        Action<CachedBlockRejection>? rejectedFile)
    {
        using var owner = store.TryAcquireOwner(candidate.Path);
        if (owner is null)
        {
            return IdentifyContended(store, candidate, rejectedFile) is { } contended
                ? new CachedBlockDeletionResult(contended, CachedBlockDeletionOutcome.InUse, null)
                : null;
        }

        if (IdentifyHeld(store, candidate, rejectedFile) is not { } file)
        {
            return null;
        }

        Hooks._beforeDelete?.Invoke(file.Path);

        try
        {
            store.Delete(file.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new CachedBlockDeletionResult(file, CachedBlockDeletionOutcome.Failed, exception.Message);
        }

        return new CachedBlockDeletionResult(file, CachedBlockDeletionOutcome.Deleted, null);
    }

    static Dictionary<string, RootKey>? SelectedRoots(IEnumerable<RootKey>? roots)
    {
        if (roots is null)
        {
            return null;
        }

        var selected = new Dictionary<string, RootKey>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            selected.TryAdd(NameStem(root.Validated()), root);
        }

        return selected;
    }

    /// <summary>
    ///     Creates the cache directory with its protection already in place, and re-applies that
    ///     protection to a directory that already exists. The second half matters as much as the
    ///     first: a directory the user created by hand, one an interrupted earlier run left
    ///     half-secured, or one restored from a backup keeps whatever permissions it carries, and
    ///     nothing else in the library ever re-checks it.
    /// </summary>
    /// <param name="path">The cache directory to create or secure.</param>
    /// <exception cref="ArgumentException"><paramref name="path" /> is null or empty.</exception>
    public static DirectoryInfo EnsureCreated(string path)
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
