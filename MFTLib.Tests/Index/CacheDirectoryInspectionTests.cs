using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class CacheDirectoryInspectionTests : TempDirectoryTestBase
{
    const ulong VolumeSerial = 0x0BADF00D;
    public CacheDirectoryInspectionTests() : base("mftlib-inspect")
    {
    }

    static void AssertReleased(string path)
    {
        using var owner = BlockOwnerLock.TryAcquire(path);
        Assert.IsNotNull(owner, "inspection must release the slot");
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.IsGreaterThan(0, exclusive.Length, "inspection must release the mapped block handle");
    }

    [TestMethod]
    public void InspectCached_HeldCorruptBlockIsInUseUntilReleased()
    {
        var path = TestBlocks.WriteCache(TestDirectory, 'T', mutate: block => block.Header.NamePoolUsed = 0);
        var before = File.ReadAllBytes(path);
        using (new FileStream(BlockOwnerLock.LockPathFor(path),
                   FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var busy = CacheDirectory.InspectCached(TestDirectory).Single();
            Assert.AreEqual(path, busy.File.Path);
            Assert.AreEqual(CachedBlockAvailability.InUse, busy.Availability);
            Assert.IsNull(busy.Validation);
            Assert.IsNull(busy.ProducerKind);
            Assert.IsNull(busy.RootDirectory);
        }

        AssertReleased(path);
        var invalid = CacheDirectory.InspectCached(TestDirectory).Single();
        Assert.AreEqual(CachedBlockAvailability.Invalid, invalid.Availability);
        Assert.AreEqual(BlockValidationResult.InvalidNameDescriptor,
            invalid.Validation);
        Assert.IsNull(invalid.ProducerKind);
        Assert.IsNull(invalid.RootDirectory);
        AssertReleased(path);
        Assert.AreSequenceEqual(before, File.ReadAllBytes(path));
        Assert.IsTrue(File.Exists(BlockOwnerLock.LockPathFor(path)));
    }

    [TestMethod]
    public void InspectCached_FilterPrecedesLockCreation()
    {
        var included = TestBlocks.WriteCache(TestDirectory, 'C');
        var excluded = TestBlocks.WriteCache(TestDirectory, 'D');
        Assert.IsFalse(File.Exists(BlockOwnerLock.LockPathFor(included)));
        Assert.IsFalse(File.Exists(BlockOwnerLock.LockPathFor(excluded)));

        var result = CacheDirectory.InspectCached(TestDirectory, new HashSet<char> { 'C' }.Select(letter => (RootKey)new VolumeKey(letter)));

        Assert.AreEqual(included, result.Single().File.Path);
        Assert.IsTrue(File.Exists(BlockOwnerLock.LockPathFor(included)));
        Assert.IsFalse(File.Exists(BlockOwnerLock.LockPathFor(excluded)));
        Assert.IsEmpty(CacheDirectory.InspectCached(TestDirectory, new HashSet<char>().Select(letter => (RootKey)new VolumeKey(letter))));
        Assert.IsFalse(File.Exists(BlockOwnerLock.LockPathFor(excluded)));
        AssertReleased(included);
    }

    [TestMethod]
    public void InspectCached_ListsADirectoryViewsMftBlockUnderItsVolumeOnly()
    {
        // A directory view shares the volume's block, which is named for the volume, so the directory has no slot of its own.
        var volumeBlock = TestBlocks.WriteCache(TestDirectory, 'T', producer: ProducerKind.Mft);
        var viewDirectory = RootKey.FromDirectory(Path.Combine(TestDirectory, "src"));

        var underVolume = CacheDirectory.InspectCached(TestDirectory, [new VolumeKey('T')]);
        var underDirectory = CacheDirectory.InspectCached(TestDirectory, [viewDirectory]);

        Assert.AreEqual(volumeBlock, underVolume.Single().File.Path);
        Assert.IsEmpty(underDirectory);
    }

    [TestMethod]
    public void InspectCached_AvailableRootsAreMaterializedAndMappingsReleased()
    {
        var enumeration = TestBlocks.WriteCache(TestDirectory, 'C');
        var mft = TestBlocks.WriteCache(TestDirectory, 'D', producer: ProducerKind.Mft);
        var statuses = CacheDirectory.InspectCached(TestDirectory)
            .OrderBy(status => status.File.Root).ToArray();

        Assert.HasCount(2, statuses);
        Assert.AreEqual(TestDirectory, statuses[0].RootDirectory);
        Assert.AreEqual("D:\\", statuses[1].RootDirectory);
        Assert.AreEqual(ProducerKind.Enumeration, statuses[0].ProducerKind);
        Assert.AreEqual(ProducerKind.Mft, statuses[1].ProducerKind);
        foreach (var status in statuses)
        {
            Assert.AreEqual(CachedBlockAvailability.Available, status.Availability);
            Assert.IsNull(status.Validation);
            Assert.AreEqual(VolumeSerial, status.File.VolumeSerial);
            Assert.AreEqual(new FileInfo(status.File.Path).Length, status.File.Size);
            AssertReleased(status.File.Path);
        }
        File.Delete(enumeration);
        File.Delete(mft);
        Assert.AreEqual(TestDirectory, statuses[0].RootDirectory);
        Assert.AreEqual("D:\\", statuses[1].RootDirectory);
    }

    [TestMethod]
    public void InspectCached_UnopenableLockIsInUseAndOtherFilesAreInspected()
    {
        var unavailable = TestBlocks.WriteCache(TestDirectory, 'C');
        Directory.CreateDirectory(BlockOwnerLock.LockPathFor(unavailable));
        var available = TestBlocks.WriteCache(TestDirectory, 'D');

        var statuses = CacheDirectory.InspectCached(TestDirectory)
            .OrderBy(status => status.File.Root).ToArray();

        Assert.HasCount(2, statuses);
        Assert.AreEqual(CachedBlockAvailability.InUse, statuses[0].Availability);
        Assert.IsNull(statuses[0].Validation);
        Assert.IsNull(statuses[0].ProducerKind);
        Assert.IsNull(statuses[0].RootDirectory);
        Assert.AreEqual(CachedBlockAvailability.Available, statuses[1].Availability);
        AssertReleased(available);
    }

    [TestMethod]
    public void InspectCached_RejectionReasonsArePreservedAndListingContinues()
    {
        TestBlocks.WriteCache(TestDirectory, 'C', mutate: block => block.Header.VolumeSerial++);
        TestBlocks.WriteCache(TestDirectory, 'D', mutate: block => block.Header.RowCount = 0);
        var shortPath = TestBlocks.CanonicalPath(TestDirectory, new VolumeKey('E'), VolumeSerial);
        File.WriteAllText(shortPath, "short");
        TestBlocks.WriteCache(TestDirectory, 'F');

        var statuses = CacheDirectory.InspectCached(TestDirectory)
            .OrderBy(status => status.File.Root).ToArray();

        Assert.HasCount(4, statuses);
        var reasons = new[] { BlockValidationResult.WrongVolumeSerial,
            BlockValidationResult.InconsistentRegions, BlockValidationResult.WrongMagic };
        for (var index = 0; index < reasons.Length; index++)
        {
            Assert.AreEqual(CachedBlockAvailability.Invalid, statuses[index].Availability);
            Assert.AreEqual(reasons[index], statuses[index].Validation);
            Assert.IsNull(statuses[index].ProducerKind);
            Assert.IsNull(statuses[index].RootDirectory);
            AssertReleased(statuses[index].File.Path);
        }
        Assert.AreEqual(CachedBlockAvailability.Available, statuses[3].Availability);
    }

    [TestMethod]
    [DataRow("out-of-range-name-id")]
    [DataRow("corrupt-name-entry")]
    public void InspectCached_WalkedRootWithCorruptRowZeroName_ReportsInvalidAndContinues(string corruption)
    {
        var corrupt = TestBlocks.WriteCache(TestDirectory, 'C', mutate: block =>
        {
            switch (corruption)
            {
                case "out-of-range-name-id":
                    block.Rows[0].NameId = block.NameEntryCount + 1;
                    break;
                case "corrupt-name-entry":
                    var nameId = (int)block.Rows[0].NameId;
                    block.NameEntries[nameId].LengthAndEncoding = 0;
                    break;
                default:
                    Assert.Fail($"Unexpected corruption mode: {corruption}");
                    break;
            }
        });
        var healthy = TestBlocks.WriteCache(TestDirectory, 'D');

        var statuses = CacheDirectory.InspectCached(TestDirectory)
            .OrderBy(status => status.File.Root).ToArray();

        Assert.HasCount(2, statuses);
        Assert.AreEqual(corrupt, statuses[0].File.Path);
        Assert.AreEqual(CachedBlockAvailability.Invalid, statuses[0].Availability);
        Assert.AreEqual(BlockValidationResult.InvalidNameDescriptor, statuses[0].Validation);
        Assert.IsNull(statuses[0].ProducerKind);
        Assert.IsNull(statuses[0].RootDirectory);
        Assert.IsNull(statuses[0].CacheTag);
        AssertReleased(corrupt);

        Assert.AreEqual(healthy, statuses[1].File.Path);
        Assert.AreEqual(CachedBlockAvailability.Available, statuses[1].Availability);
        Assert.IsNull(statuses[1].Validation);
        Assert.AreEqual(ProducerKind.Enumeration, statuses[1].ProducerKind);
        Assert.AreEqual(TestDirectory, statuses[1].RootDirectory);
        AssertReleased(healthy);
    }

    [TestMethod]
    public void InspectCached_UnrecognizedProducerHasNoRoot()
    {
        var path = TestBlocks.WriteCache(TestDirectory, 'C', producer: (ProducerKind)99);
        var result = CacheDirectory.InspectCached(TestDirectory).Single();
        Assert.AreEqual(CachedBlockAvailability.Available, result.Availability);
        Assert.IsNull(result.Validation);
        Assert.AreEqual((ProducerKind)99, result.ProducerKind);
        Assert.IsNull(result.RootDirectory);
        AssertReleased(path);
    }

    [TestMethod]
    public void InspectCached_MissingEmptyAndUnrecognizedListingsAreEmpty()
    {
        Assert.IsEmpty(CacheDirectory.InspectCached(Path.Combine(TestDirectory, "missing")));
        Assert.IsEmpty(CacheDirectory.InspectCached(TestDirectory));
        var unrelated = Path.Combine(TestDirectory, "notes.mlix");
        File.WriteAllText(unrelated, "not a cache name");
        Assert.IsEmpty(CacheDirectory.InspectCached(TestDirectory));
        Assert.IsFalse(File.Exists(BlockOwnerLock.LockPathFor(unrelated)));
    }

    [TestMethod]
    public void InspectCached_RejectsNullAndEmptyPaths()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => CacheDirectory.InspectCached(null!));
        Assert.ThrowsExactly<ArgumentException>(() => CacheDirectory.InspectCached(string.Empty));
    }

    [TestMethod]
    public void CacheCommands_RejectMalformedPaths()
    {
        var malformed = $"{TestDirectory}\0bad";
        Assert.ThrowsExactly<ArgumentException>(() => CacheDirectory.InspectCached(malformed));
        Assert.ThrowsExactly<ArgumentException>(() => CacheDirectory.DeleteCached(malformed));
    }
}
