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
                // A killed process can leave ".retired-*" and ".growing-*" siblings; swept here,
                // under the held owner lock.
                CleanupStaleSiblings();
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
        ///     Takes the root's per-block owner lock if this index does not already hold it.
        ///     False means the lock could not be acquired because of contention or an access or I/O failure.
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

            var ownerLock = BlockOwnerLock.TryAcquire(CanonicalBlockPath());
            if (ownerLock is null)
            {
                return false;
            }

            lock (StateLock)
            {
                _canonicalLock = ownerLock;
            }

            return true;
        }

        /// <summary>The caller holds <see cref="StateLock" />.</summary>
        public void ReleaseCanonicalOwnershipLocked()
        {
            var owned = _canonicalLock;
            _canonicalLock = null;
            owned?.Dispose();
        }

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
                    foreach (var path in Hooks.EnumerateCacheFiles(creation.CacheDirectoryPath, blockFileName + suffix))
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
