using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The public cache-slot ownership fixture of MFTLibTestExtensions: every member is exercised here and
///     judged by <see cref="CacheDirectory.InspectCached" />, the production reader of slot ownership.
/// </summary>
[TestClass]
public sealed class SyntheticCacheSlotTests : IDisposable
{
    const ulong Serial = 0x1234;
    static readonly VolumeKey Volume = new('T');
    TempDirectory _directoryOwner = null!;
    string _cacheDirectory = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directoryOwner = new TempDirectory("mftlib-slot");
        _cacheDirectory = _directoryOwner.Path;
    }

    [TestCleanup]
    public void Cleanup() => _directoryOwner.Dispose();

    public void Dispose() => Cleanup();

    string WriteCorruptBlock()
    {
        var path = SyntheticBlock.CachedPath(_cacheDirectory, Volume, Serial);
        File.WriteAllBytes(path, new byte[64]);
        return path;
    }

    [TestMethod]
    public void Acquire_HeldCorruptBlockIsInUseUntilDisposedThenInvalid()
    {
        var blockPath = WriteCorruptBlock();
        var before = File.ReadAllBytes(blockPath);
        using (var slot = SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial))
        {
            Assert.AreEqual(blockPath, slot.BlockPath);
            var busy = CacheDirectory.InspectCached(_cacheDirectory).Single();
            Assert.AreEqual(blockPath, busy.File.Path);
            Assert.AreEqual(CachedBlockAvailability.InUse, busy.Availability);
        }

        Assert.AreEqual(CachedBlockAvailability.Invalid,
            CacheDirectory.InspectCached(_cacheDirectory).Single().Availability);
        Assert.AreSequenceEqual(before, File.ReadAllBytes(blockPath));
    }

    [TestMethod]
    public void Acquire_DoesNotRequireABlockAndNeverCreatesOne()
    {
        using var slot = SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial);

        Assert.IsFalse(File.Exists(slot.BlockPath));
        Assert.IsTrue(File.Exists(SyntheticCacheSlot.LockPathFor(slot.BlockPath)));
    }

    [TestMethod]
    public void Acquire_WhileAnotherSlotHoldsItThrowsAndTheOwnerKeepsIt()
    {
        WriteCorruptBlock();
        using var slot = SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial);

        Assert.ThrowsExactly<InvalidOperationException>(
            () => SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial));
        Assert.AreEqual(CachedBlockAvailability.InUse,
            CacheDirectory.InspectCached(_cacheDirectory).Single().Availability);
    }

    [TestMethod]
    public void Acquire_AfterDisposeSucceedsAgain()
    {
        SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial).Dispose();

        using var again = SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial);

        Assert.IsTrue(File.Exists(SyntheticCacheSlot.LockPathFor(again.BlockPath)));
    }

    [TestMethod]
    public void Dispose_KeepsTheLockFileAndIsIdempotent()
    {
        var slot = SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial);
        var lockPath = SyntheticCacheSlot.LockPathFor(slot.BlockPath);

        slot.Dispose();
        slot.Dispose();

        Assert.IsTrue(File.Exists(lockPath));
    }

    [TestMethod]
    public void Acquire_CreatesAMissingCacheDirectory()
    {
        var nested = Path.Combine(_cacheDirectory, "nested");

        using var slot = SyntheticCacheSlot.Acquire(nested, Volume, Serial);

        Assert.IsTrue(File.Exists(SyntheticCacheSlot.LockPathFor(slot.BlockPath)));
    }

    [TestMethod]
    public void LockPathFor_NamesTheSiblingOfTheBlockTheSlotHolds()
    {
        var blockPath = SyntheticBlock.CachedPath(_cacheDirectory, Volume, Serial);
        using var slot = SyntheticCacheSlot.Acquire(_cacheDirectory, Volume, Serial);

        Assert.AreEqual(blockPath, slot.BlockPath);
        Assert.AreEqual(blockPath + ".lock", SyntheticCacheSlot.LockPathFor(slot.BlockPath));
    }

    [TestMethod]
    public void LockPathFor_NamesTheFileInspectionLeavesBehind()
    {
        var blockPath = WriteCorruptBlock();
        CacheDirectory.InspectCached(_cacheDirectory);

        Assert.IsTrue(File.Exists(SyntheticCacheSlot.LockPathFor(blockPath)));
    }

    [TestMethod]
    public void ArgumentValidation_RejectsEmptyPaths()
    {
        Assert.ThrowsExactly<ArgumentException>(() => SyntheticCacheSlot.Acquire("", Volume, Serial));
        Assert.ThrowsExactly<ArgumentException>(() => SyntheticCacheSlot.LockPathFor(""));
    }
}
