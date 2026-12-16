using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The default delete-pending detector accepts a new parent only when it is the live <c>$Deleted</c> row under a
///     live <c>$Extend</c> row whose parent is the volume root, record 5, which is its own parent and in use.
/// </summary>
[TestClass]
public sealed class ExtendDeletedTargetTests : IDisposable
{
    const uint RootRow = 5;
    const uint ExtendRow = 11;
    const uint DeletedRow = 30;

    readonly MemoryBlockDirectory _directory = new("mftlib-extend-deleted");

    public void Dispose() => _directory.Dispose();

    // The three rows written in record order; each argument overrides one fact of the chain.
    bool Matches(ulong parentRecord, string deletedName = "$Deleted", RowFlags deletedFlags = RowFlags.InUse | RowFlags.Directory,
        uint? deletedParent = null, string extendName = "$Extend", RowFlags extendFlags = RowFlags.InUse | RowFlags.Directory,
        uint extendParent = RootRow, RowFlags rootFlags = RowFlags.InUse | RowFlags.Directory, uint rootParent = RootRow,
        string rootName = ".")
    {
        using var block = TestBlocks.Create(Path.Combine(_directory.Path, "T-000000000BADF00D.mlix"));
        var writer = new BlockWriter(block);
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(RootRow, rootName, new RowColumns(rootParent, rootFlags, 16, 0, 0, 0)));
        Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(ExtendRow, extendName, new RowColumns(extendParent, extendFlags, 16, 0, 0, 0)));
        Assert.AreEqual(WriteRefusal.None,
            writer.TryWriteRow(DeletedRow, deletedName, new RowColumns(deletedParent ?? ExtendRow, deletedFlags, 16, 0, 0, 0)));
        return ExtendDeletedTarget.Matches(block, parentRecord, "ignored");
    }

    [TestMethod]
    public void Matches_TheLiveDeletedRowUnderTheLiveExtendRowUnderTheRoot_IgnoringNameCase()
    {
        Assert.IsTrue(Matches(DeletedRow));
        Assert.IsTrue(Matches(DeletedRow, deletedName: "$deleted", extendName: "$EXTEND"));
    }

    [TestMethod]
    [DataRow(5UL, DisplayName = "the volume root itself")]
    [DataRow(31UL, DisplayName = "a record past the last row")]
    public void Matches_RefusesARecordThatIsTheRootOrPastTheRows(ulong parentRecord)
    {
        Assert.IsFalse(Matches(parentRecord));
    }

    [TestMethod]
    public void Matches_RefusesADeletedRowThatIsDeletedOrNamedOtherwise()
    {
        Assert.IsFalse(Matches(DeletedRow, deletedFlags: RowFlags.InUse | RowFlags.Tombstone));
        Assert.IsFalse(Matches(DeletedRow, deletedName: "$Delete"));
        Assert.IsFalse(Matches(DeletedRow, deletedName: "$Deleted2"));
    }

    [TestMethod]
    [DataRow(DeletedRow, DisplayName = "its own parent")]
    [DataRow(RootRow, DisplayName = "the volume root")]
    [DataRow(62u, DisplayName = "a row past the last one")]
    public void Matches_RefusesADeletedRowWhoseParentCannotBeTheExtendDirectory(uint deletedParent)
    {
        Assert.IsFalse(Matches(DeletedRow, deletedParent: deletedParent));
        Assert.IsFalse(Matches(DeletedRow, deletedParent: deletedParent, rootName: "$Extend"),
            "a root row that happens to be named $Extend does not stand in for the extend directory");
    }

    [TestMethod]
    public void Matches_RefusesAnExtendRowThatIsDeletedOrNamedOtherwise()
    {
        Assert.IsFalse(Matches(DeletedRow, extendFlags: RowFlags.InUse | RowFlags.Tombstone));
        Assert.IsFalse(Matches(DeletedRow, extendName: "$Extended"));
    }

    [TestMethod]
    public void Matches_RefusesAnExtendRowThatIsNotDirectlyUnderAUsableRoot()
    {
        Assert.IsFalse(Matches(DeletedRow, extendParent: 4), "the parent is not record 5");
        Assert.IsFalse(Matches(DeletedRow, rootFlags: RowFlags.None), "record 5 is not in use");
        Assert.IsFalse(Matches(DeletedRow, rootParent: 0), "record 5 is not its own parent");
    }
}
