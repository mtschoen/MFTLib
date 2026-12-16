using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// A record whose attributes cannot be trusted is left out of the parse and costs its neighbours nothing; a
// nonresident $DATA that does not carry the file's base size leaves the size unknown instead.
public partial class DumpParseNativeTests
{
    const int AttributeRecordLengthOffset = 4;
    const int ResidentValueOffsetOffset = 0x14;
    const int NonresidentLowestVcnOffset = 0x10;
    const int NonresidentFileSizeOffset = 0x30;
    const int StandardInformationLength = 0x18 + 48;
    const int FileNameLength = 0x70;

    // The attribute to damage and the field of it that holds the bad value. A shortened attribute would shift the
    // walk onto its own bytes, so the end marker goes where its shortened length ends: only the attribute's own
    // check can then refuse the record.
    public static IEnumerable<object[]> RecordsWithAMalformedAttribute =>
    [
        ["standard information value starts inside its header", AttributeKind.StandardInformation, ResidentValueOffsetOffset, (ushort)0x10, false],
        ["standard information value starts past its fields", AttributeKind.StandardInformation, ResidentValueOffsetOffset, (ushort)0x40, false],
        ["standard information too short for its fields", AttributeKind.StandardInformation, AttributeRecordLengthOffset, (ushort)0x30, true],
        ["file name value starts inside its header", AttributeKind.FileName, ResidentValueOffsetOffset, (ushort)0x10, false],
        ["file name too short for its fixed part", AttributeKind.FileName, AttributeRecordLengthOffset, (ushort)0x40, true],
        ["nonresident data shorter than its header", AttributeKind.NonresidentData, AttributeRecordLengthOffset, (ushort)0x20, true]
    ];

    public enum AttributeKind
    {
        StandardInformation,
        FileName,
        NonresidentData
    }

    [TestMethod]
    [DynamicData(nameof(RecordsWithAMalformedAttribute))]
    [TestCategory("DumpFile")]
    public void Parse_RecordWithAMalformedAttribute_IsLeftOutAndItsNeighboursStay(string description,
        AttributeKind kind, int field, ushort value, bool endsThere)
    {
        var dump = DumpWithDamagedNotes(kind, field, BitConverter.GetBytes(value), endsThere ? value : null);
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, dump);

        var records = DirectParse.ParseFile(path, out _, 16);

        Assert.DoesNotContain(record => record.FileName == "Notes.txt", records, description);
        Assert.Contains(record => record.FileName == "leaf.txt", records, description);
        Assert.Contains(record => record.FileName == "documents", records, description);
        Assert.HasCount(6, records);
    }

    [TestMethod]
    [DataRow(NonresidentLowestVcnOffset, 1L, DisplayName = "a later piece of the stream")]
    [DataRow(NonresidentFileSizeOffset, -5L, DisplayName = "a negative file size")]
    [TestCategory("DumpFile")]
    public void Parse_NonresidentDataThatDoesNotCarryTheBaseSize_LeavesTheSizeUnknown(int field, long value)
    {
        var dump = DumpWithDamagedNotes(AttributeKind.NonresidentData, field, BitConverter.GetBytes(value));
        var path = MftDumpFixture.WriteFile(TemporaryDirectoryPath, dump);

        var records = DirectParse.ParseFile(path, out _, 16);

        var notes = records.Single(record => record.FileName == "Notes.txt");
        Assert.IsFalse(notes.SizeKnown);
        Assert.AreEqual(0L, notes.Size);
        Assert.HasCount(7, records);
    }

    // The standard tree with record 7 (Notes.txt) holding a nonresident $DATA, its bytes at field of the given attribute overwritten.
    static byte[] DumpWithDamagedNotes(AttributeKind kind, int field, byte[] bytes, int? endMarkerOffset = null)
    {
        var records = MftDumpFixture.StandardRecords();
        records[7] = records[7] with { NonResidentData = true };
        var dump = MftDumpFixture.Build(1024, 16, records);
        var record = dump.AsSpan(7 * 1024, 1024);
        var attribute = MftDumpFixture.FirstAttributeOffset(record);
        attribute += kind switch
        {
            AttributeKind.StandardInformation => 0,
            AttributeKind.FileName => StandardInformationLength,
            _ => StandardInformationLength + FileNameLength
        };
        bytes.CopyTo(record[(attribute + field)..]);
        if (endMarkerOffset is { } endsAt)
        {
            BitConverter.GetBytes(uint.MaxValue).CopyTo(record[(attribute + endsAt)..]);
        }

        return dump;
    }
}
