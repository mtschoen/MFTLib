using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class NamedBlockSectionTests : IDisposable
{
    static readonly DateTime Moment = new(2026, 9, 2, 8, 0, 0, DateTimeKind.Utc);

    TempDirectory _directory = null!;
    string _blockPath = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = new TempDirectory("mftlib-named");
        _blockPath = Path.Combine(_directory.Path, "T-000000000BADF00D.mlix");
    }

    public void Dispose() => _directory.Dispose();

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void BuildSectionName_HasTheFixedLengthTheAdmissionCheckAssumes()
    {
        Assert.AreEqual(BlockSectionNaming.Length, NamedBlockSection.BuildSectionName('T').Length);
        Assert.AreEqual(BlockSectionNaming.Length, NamedBlockSection.BuildSectionName('z').Length);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void CreateThenOpenExisting_SeesTheSameRows()
    {
        var sectionName = NamedBlockSection.BuildSectionName('T');
        var options = TestBlocks.Options(_blockPath, ProducerKind.Mft,
            slotCapacity: BlockLayout.ComputeSlotCapacity(64),
            namePoolCapacity: BlockLayout.ComputeNamePoolCapacity(1024), rootRow: 5);

        var (creatorBlock, lifetime) = NamedBlockSection.Create(options, sectionName);
        using (lifetime)
        using (creatorBlock)
        {
            using var openedBlock = NamedBlockSection.OpenExisting(sectionName, deleteOnClose: false);
            var writer = new BlockWriter(openedBlock);
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(5, ".", new RowColumns(5, RowFlags.InUse | RowFlags.Directory,
                (uint)FileAttributes.Directory, 0, Moment.Ticks, 0)));

            // The creator's mapping and the opener's mapping are the same pages, so the row
            // the opener wrote is visible through the creator's view with no flush.
            Assert.AreEqual(RowFlags.InUse | RowFlags.Directory, creatorBlock.Rows[5].Flags);
            Assert.AreEqual(5u, creatorBlock.Header.RootRow);
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Create_MappingConstructionFails_DeletesTheFileAndDisposesTheStream()
    {
        var sectionName = NamedBlockSection.BuildSectionName('T');
        var firstOptions = TestBlocks.Options(_blockPath, ProducerKind.Mft, namePoolCapacity: 256);
        var (firstBlock, firstLifetime) = NamedBlockSection.Create(firstOptions, sectionName);
        using (firstLifetime)
        using (firstBlock)
        {
            // A second create under the same already-published section name makes
            // MemoryMappedFile.CreateFromFile itself throw, before ownership transfers,
            // exercising the branch that deletes the second file and disposes its stream.
            var secondPath = Path.Combine(_directory.Path, "second.mlix");
            var secondOptions = TestBlocks.Options(secondPath, ProducerKind.Mft, namePoolCapacity: 256, volumeSerial: 0x0BADF00E);

            Assert.ThrowsExactly<IOException>(() => NamedBlockSection.Create(secondOptions, sectionName));

            Assert.IsFalse(File.Exists(secondPath), "a failed create must not leave a header-less file behind");
        }
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Create_FileOpenFails_PreservesTheExistingFile()
    {
        const string originalContents = "existing block";
        File.WriteAllText(_blockPath, originalContents);
        var options = TestBlocks.Options(_blockPath, ProducerKind.Mft, namePoolCapacity: 256);
        var sectionName = NamedBlockSection.BuildSectionName('T');

        using (File.Open(_blockPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            Assert.ThrowsExactly<IOException>(() => NamedBlockSection.Create(options, sectionName));
        }

        Assert.AreEqual(originalContents, File.ReadAllText(_blockPath));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void OpenExisting_UnknownSectionName_ThrowsFileNotFound()
    {
        Assert.ThrowsExactly<FileNotFoundException>(() =>
            NamedBlockSection.OpenExisting(NamedBlockSection.BuildSectionName('Z'), deleteOnClose: false));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void Create_WithARootThatFailsValidation_ThrowsAndPublishesNoSectionOrFile()
    {
        var sectionName = NamedBlockSection.BuildSectionName('T');
        var options = TestBlocks.Options(_blockPath, ProducerKind.Mft, namePoolCapacity: 256) with { Root = default };

        Assert.ThrowsExactly<ArgumentException>(() => NamedBlockSection.Create(options, sectionName));

        Assert.IsFalse(File.Exists(_blockPath), "a failed create must not leave a header-less file behind");
        Assert.ThrowsExactly<FileNotFoundException>(() => NamedBlockSection.OpenExisting(sectionName, deleteOnClose: false));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void OpenExisting_SectionShorterThanTheHeader_IsRefusedAsWrongMagic()
    {
        var sectionName = NamedBlockSection.BuildSectionName('T');
        using var tooShort = MemoryMappedFile.CreateNew(sectionName, 64);

        var failure = Assert.ThrowsExactly<InvalidDataException>(() =>
            NamedBlockSection.OpenExisting(sectionName, deleteOnClose: false));

        StringAssert.Contains(failure.Message, nameof(BlockValidationResult.WrongMagic));
        StringAssert.Contains(failure.Message, sectionName);
    }
}
