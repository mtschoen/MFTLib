using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Bases whose names live only in extension records are named once every slice is merged: what they take from
// the name, what happens when several wait, and what a failed merge of them leaves behind.
public partial class DumpParseNativeTests
{
    // The first four ordinals of a parse are the result and the two read buffers, then the entry array's
    // allocation; the string pool is the fifth and the first growth of either array is the sixth.
    const int FirstGrowthOrdinal = 6;

    // The entry array starts at 1024 rows; the dump's own rows are record 0, the root and the fillers.
    const int InitialEntryCapacity = 1024;

    [TestMethod]
    [TestCategory("DumpFile")]
    public void Parse_BaseWithoutStandardInformationNamedInExtension_TakesItsAttributesAndTimeFromTheName()
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, ExtensionNameFixture.Build(
            new ExtensionNameFixture.Options { BaseOmitsStandardInformation = true }));

        var records = DirectParse.ParseFile(path, out _, 8);

        var directory = records.Single(record => record.RecordNumber == ExtensionNameFixture.BaseRecordNumber);
        Assert.AreEqual(ExtensionNameFixture.DirectoryName, directory.FileName);
        Assert.IsTrue(directory.IsDirectory, "the record header still says directory");
        Assert.AreEqual(FileAttributes.Archive, directory.FileAttributes, "the attributes word is the name's");
        Assert.AreEqual(MftDumpFixture.BaseFileTime, directory.ModifiedFileTime);
    }

    [TestMethod]
    [DataRow(1u, DisplayName = "OneThread")]
    [DataRow(4u, DisplayName = "FourThreads")]
    [TestCategory("DumpFile")]
    public void Parse_SeveralBasesNamedInExtensions_EmitsEachWithItsOwnNameInRecordOrder(uint threadCount)
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, ExtensionNameFixture.Build(
            new ExtensionNameFixture.Options { SecondSpilledBase = true }));
        NativeTestHooks.NativeSetMaxThreads(threadCount);

        var records = DirectParse.ParseFile(path, out _, 8);

        Assert.AreEqual(ExtensionNameFixture.DirectoryName,
            records.Single(record => record.RecordNumber == ExtensionNameFixture.BaseRecordNumber).FileName);
        Assert.AreEqual(ExtensionNameFixture.SecondBaseName,
            records.Single(record => record.RecordNumber == ExtensionNameFixture.SecondBaseRecordNumber).FileName);
        CollectionAssert.AreEqual(records.Select(record => record.RecordNumber).Order().ToArray(),
            records.Select(record => record.RecordNumber).ToArray(), "Rows stay in record order");
    }

    // One spilled base after `fillerCount` named rows: the base is the row that outgrows the entry array.
    [TestMethod]
    [DataRow(InitialEntryCapacity - 3, DisplayName = "FitsTheInitialArray")]
    [DataRow(InitialEntryCapacity - 2, DisplayName = "GrowsTheArray")]
    [TestCategory("DumpFile")]
    public void Parse_NamedBaseAppendedAtTheEndOfTheEntryArray_IsKeptBesideTheScannedRows(int fillerCount)
    {
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, SpilledBaseAfterFillers(fillerCount));

        var records = DirectParse.ParseFile(path, out _, 4096);

        Assert.HasCount(2 + fillerCount + 1, records);
        Assert.AreEqual(ExtensionNameFixture.DirectoryName, records[^1].FileName);
    }

    [TestMethod]
    [TestCategory("DumpFile")]
    public void Parse_NamedBaseThatCannotGrowTheEntryArray_FailsKeepingTheScannedRows()
    {
        var fillerCount = InitialEntryCapacity - 2;
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, SpilledBaseAfterFillers(fillerCount));

        var result = ParseHeader(path, 4096, FirstGrowthOrdinal);

        Assert.AreEqual("Failed to grow entry array", result.ErrorMessage);
        Assert.AreEqual((ulong)InitialEntryCapacity, result.UsedRecords, "the rows scanned before the base stay");
    }

    // 700 names of 64 units outgrow the initial string pool of 32768 units while the 700 rows stay inside the
    // initial entry array, so the first growth is the string pool's; one thread makes one slice.
    [TestMethod]
    [TestCategory("DumpFile")]
    public void Parse_StringPoolGrowthFails_ReturnsTheErrorWithNoRows()
    {
        var records = MftDumpFixture.StandardRecords();
        for (var number = 11; number < 711; number++)
        {
            records[number] = new DumpRecord(new string((char)('a' + (number % 26)), 64), 5) { Size = 1 };
        }

        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, MftDumpFixture.Build(1024, 720, records));
        NativeTestHooks.NativeSetMaxThreads(1);

        var result = ParseHeader(path, 1024, FirstGrowthOrdinal);

        Assert.AreEqual("Failed to grow string pool", result.ErrorMessage);
        Assert.AreEqual(0UL, result.UsedRecords, "the only slice failed to merge");
    }

    static byte[] SpilledBaseAfterFillers(int fillerCount)
    {
        const int firstFiller = 6;
        var records = new Dictionary<int, DumpRecord>
        {
            [0] = new DumpRecord("$MFT", 5),
            [5] = new DumpRecord(".", 5) { IsDirectory = true }
        };
        var baseRecord = firstFiller + fillerCount;
        for (var number = firstFiller; number < baseRecord; number++)
        {
            records[number] = new DumpRecord("f" + number, 5) { Size = 1 };
        }

        records[baseRecord] = new DumpRecord(ExtensionNameFixture.DirectoryName, 5)
        {
            IsDirectory = true,
            Size = null,
            SequenceNumber = ExtensionNameFixture.BaseSequenceNumber,
            AttributeList = true,
            OmitFileName = true
        };
        records[baseRecord + 1] = new DumpRecord(ExtensionNameFixture.DirectoryName, 5)
        {
            Size = null,
            SequenceNumber = ExtensionNameFixture.ExtensionSequenceNumber,
            OmitStandardInformation = true,
            BaseReference = ((ulong)ExtensionNameFixture.BaseSequenceNumber << 48) | (uint)baseRecord
        };
        return MftDumpFixture.Build(1024, baseRecord + 2, records);
    }
}
