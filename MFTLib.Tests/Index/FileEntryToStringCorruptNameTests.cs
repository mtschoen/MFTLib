using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Issue 1536: <see cref="FileEntry.ToString" /> never throws, so a refusal message that interpolates the
///     entry reports the refusal even when the entry's name data is corrupt.
/// </summary>
[TestClass]
public class FileEntryToStringCorruptNameTests
{
    static readonly DateTime Moment = new(2026, 9, 13, 0, 0, 0, DateTimeKind.Utc);

    static (SyntheticBlockBuilder Builder, RootBlock Snapshot, uint Row) CorruptNameEntry(RootKind? kind)
    {
        var builder = new SyntheticBlockBuilder();
        builder.MutateHeader((ref header) =>
        {
            header.ProducerKind = ProducerKind.Mft;
            header.RootRow = 5;
            header.ScanShape = SyntheticScanShape.Default(ProducerKind.Mft);
        });
        builder.AddRowAt(5, ".", new RowColumns(5, RowFlags.InUse | RowFlags.Directory, 0, 0, Moment.Ticks, 5));
        var file = builder.AddRowAt(9, "report.pdf", new RowColumns(5, RowFlags.InUse, 0, 10, Moment.Ticks, 1));
        var publishedId = builder.OpenForWriting().Rows[(int)file].NameId;
        builder.Complete(Moment);
        builder.MutateNameDescriptor(file, publishedId | RootKind.TerminalSegmentFlag);
        var block = builder.OpenForReading(out _)!;
        var snapshot = new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TestRootDirectory.For('T'), kind: kind);
        return (builder, snapshot, file);
    }

    [TestMethod]
    public async Task ToString_OfAnEntryWithACorruptName_DoesNotThrowAndNamesTheRecordKey()
    {
        var (builder, snapshot, row) = CorruptNameEntry(null);
        using (builder)
        {
            try
            {
                var entry = FileEntry.Create(snapshot, row);
                Assert.ThrowsExactly<InvalidDataException>(() => entry.Name);

                var text = entry.ToString();

                StringAssert.Contains(text, entry.RecordKey.ToString());
            }
            finally
            {
                await new[] { snapshot }.ReleaseNowAsync();
            }
        }
    }

    [TestMethod]
    public async Task Open_OfADumpEntryWithACorruptName_ThrowsTheDumpRefusal()
    {
        var (builder, snapshot, row) = CorruptNameEntry(RootKind.Dump);
        using (builder)
        {
            try
            {
                var entry = FileEntry.Create(snapshot, row);

                var refusal = Assert.ThrowsExactly<InvalidOperationException>(() => entry.OpenStream(FileAccess.Read));

                StringAssert.Contains(refusal.Message, "cannot be opened through the index");
            }
            finally
            {
                await new[] { snapshot }.ReleaseNowAsync();
            }
        }
    }
}
