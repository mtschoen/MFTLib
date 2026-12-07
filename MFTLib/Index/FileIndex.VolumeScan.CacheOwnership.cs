namespace MFTLib.Index;

public sealed partial class FileIndex
{
    internal sealed partial class VolumeScan
    {
        enum CanonicalSlotOutcome
        {
            NotOwned,
            Owned,
            DeclinedInUse
        }

        CanonicalSlotOutcome ResolveCanonicalOwnership(bool writes)
        {
            if (!CanOwnCanonicalSlot)
            {
                return CanonicalSlotOutcome.NotOwned;
            }

            if (EnsureCanonicalOwnership())
            {
                return CanonicalSlotOutcome.Owned;
            }

            return !writes ? CanonicalSlotOutcome.DeclinedInUse : CanonicalSlotOutcome.NotOwned;
        }

        bool CanOwnCanonicalSlot => Options.CacheMode != CacheMode.Disabled && !Resolved.VolumeNotReady;

        string CanonicalBlockPath() =>
            Path.Combine(creation.CacheDirectoryPath, CacheDirectory.BlockFileName(BlockRoot, Resolved.VolumeSerial));

        CacheLocation? DescribeCacheLocation(bool ownsCanonicalSlot) =>
            Options.CacheMode == CacheMode.Disabled
                ? null
                : ownsCanonicalSlot
                    ? CacheLocation.OwnedCanonical
                    : CacheLocation.PrivateFallback;

        /// <summary>
        ///     Takes the root's per-block owner lock if this index does not already hold it, and on taking it
        ///     sweeps the stale siblings a killed process can leave, before this index renames or writes
        ///     anything in the slot: at open, and on a rescan that moves a privately scanned root into a slot
        ///     another index has freed. A scan never holds a canonical block without the lock, so nothing the
        ///     sweep finds is a file this scan renamed aside. Called with the lifecycle gate held and neither
        ///     the write gate nor <see cref="StateLock" />. False means the lock could not be acquired because
        ///     of contention or an access or I/O failure.
        /// </summary>
        bool EnsureCanonicalOwnership()
        {
            lock (StateLock)
            {
                if (_canonicalLock is not null)
                {
                    return true;
                }
            }

            var ownerLock = Store.TryAcquireOwner(CanonicalBlockPath());
            if (ownerLock is null)
            {
                return false;
            }

            lock (StateLock)
            {
                _canonicalLock = ownerLock;
            }

            CleanupStaleSiblings();
            return true;
        }

        /// <summary>
        ///     Whether this index holds the root's owner lock. Read under the lifecycle gate, which every
        ///     acquisition also holds, so the answer stands until the caller acquires or releases the lock.
        /// </summary>
        bool HoldsCanonicalOwnership()
        {
            lock (StateLock)
            {
                return _canonicalLock is not null;
            }
        }

        /// <summary>The caller holds <see cref="StateLock" />.</summary>
        public void ReleaseCanonicalOwnershipLocked()
        {
            var owned = _canonicalLock;
            _canonicalLock = null;
            owned?.Dispose();
        }

        IEnumerable<string> ListCacheFiles(string pattern) =>
            Hooks.EnumerateCacheFiles?.Invoke(creation.CacheDirectoryPath, pattern) ??
            Store.EnumerateEntries(creation.CacheDirectoryPath, pattern).Select(entry => entry.Path);

        /// <summary>
        ///     Deletes the siblings a killed process can leave beside the canonical file: a <c>.retired-*</c> file a
        ///     rescan or a watch growth renamed aside, and a <c>.growing-*</c> replacement an enumeration or a watch
        ///     growth was still writing. Runs under the owner lock, before this index writes the slot.
        /// </summary>
        void CleanupStaleSiblings()
        {
            var blockFileName = CacheDirectory.BlockFileName(BlockRoot, Resolved.VolumeSerial);
            try
            {
                foreach (var suffix in (ReadOnlySpan<string>)[".retired-*", ".growing-*"])
                {
                    foreach (var path in ListCacheFiles(blockFileName + suffix))
                    {
                        TryDeleteBestEffort(path,
                            $"sweeping a stale \"{suffix}\" sibling left by a killed process");
                    }
                }
            }
            catch (IOException)
            {
                // Best effort: an inaccessible cache directory is reported by the warm-start
                // attempt that follows, not here.
            }
            catch (UnauthorizedAccessException)
            {
                // Same reasoning as the IOException case above.
            }
        }
    }
}
