using System.Buffers.Binary;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// A volume scan passes over an in-use record it cannot decode, and counts it, so the record does not vanish from the
// inventory without a trace. A record that is not in use has nothing to report.
public partial class NativeMftProcessingTests
{
    const int RecordFlagsOffset = 0x16;
    const int BaseReferenceOffset = 0x20;

    public enum RecordDamage
    {
        BadMagic,
        MalformedChain,
        MalformedExtensionChain,
        InvalidFixup
    }

    [TestMethod]
    [DataRow(RecordDamage.BadMagic)]
    [DataRow(RecordDamage.MalformedChain)]
    [DataRow(RecordDamage.MalformedExtensionChain)]
    [DataRow(RecordDamage.InvalidFixup)]
    public void ParseMFTRecords_InUseRecordThatCannotBeDecoded_IsCounted(RecordDamage damage)
    {
        var image = BuildEightFileImage(8 * 1024);
        Damage(image, 2, damage);

        var result = NativeTestHooks.ParseImage(image);

        Assert.AreEqual(string.Empty, result.ErrorMessage);
        Assert.AreEqual(1UL, result.OmittedRecords);
        Assert.DoesNotContain("f2.bin", ReadNames(image));
        Assert.Contains("f3.bin", ReadNames(image));
    }

    [TestMethod]
    [DataRow(RecordDamage.BadMagic)]
    [DataRow(RecordDamage.MalformedChain)]
    [DataRow(RecordDamage.MalformedExtensionChain)]
    [DataRow(RecordDamage.InvalidFixup)]
    public void ParseMFTRecords_FreedRecordThatCannotBeDecoded_IsNotCounted(RecordDamage damage)
    {
        var image = BuildEightFileImage(8 * 1024);
        Damage(image, 2, damage);
        image[RecordOffset(2) + RecordFlagsOffset] = 0;

        var result = NativeTestHooks.ParseImage(image);

        Assert.AreEqual(string.Empty, result.ErrorMessage);
        Assert.AreEqual(0UL, result.OmittedRecords);
    }

    // Past one chunk and one worker, each damaged record is still counted once.
    [TestMethod]
    public void ParseMFTRecords_SeveralUndecodableRecordsAcrossChunks_AreEachCountedOnce()
    {
        var image = BuildEightFileImage(8 * 1024);
        Damage(image, 1, RecordDamage.BadMagic);
        Damage(image, 4, RecordDamage.MalformedChain);
        Damage(image, 6, RecordDamage.InvalidFixup);

        var result = NativeTestHooks.ParseImage(image, bufferSizeRecords: 3);

        Assert.AreEqual(3UL, result.OmittedRecords);
    }

    static int RecordOffset(int number) => 4096 + (number * 1024);

    static void Damage(byte[] image, int number, RecordDamage damage)
    {
        var record = image.AsSpan(RecordOffset(number), 1024);
        var firstAttribute = MftDumpFixture.FirstAttributeOffset(record);
        switch (damage)
        {
            case RecordDamage.BadMagic:
                "BAAD"u8.CopyTo(record);
                break;
            case RecordDamage.InvalidFixup:
                record[510] ^= 0xFF;
                break;
            case RecordDamage.MalformedExtensionChain:
                BinaryPrimitives.WriteUInt64LittleEndian(record[BaseReferenceOffset..], (1UL << 48) | 7);
                BinaryPrimitives.WriteUInt32LittleEndian(record[(firstAttribute + 4)..], 0);
                break;
            default:
                BinaryPrimitives.WriteUInt32LittleEndian(record[(firstAttribute + 4)..], 0);
                break;
        }
    }
}
