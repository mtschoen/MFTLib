using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A block is only built over a mapping its layout fits. Options that name a layout the mapping cannot hold, or a
///     layout with no room for posting deltas, are refused before any byte is written, and the half-created block is
///     removed from the store so the next open does not meet a header-less leftover.
/// </summary>
[TestClass]
public sealed class BlockFileLayoutGuardTests
{
    const string BlockName = "T-000000000BADF00D.mlix";

    static string PathIn(string directory) => Path.Combine(directory, BlockName);

    [TestMethod]
    public void Create_WithNoRoomForPostingDeltas_IsRefusedAndLeavesNothingInTheStore()
    {
        using var store = new MemoryBlockStore(new FakeTimeProvider());
        var directory = Path.Combine(Path.GetTempPath(), $"mftlib-layout-guard-{Guid.NewGuid():N}");
        store.PrepareDirectory(directory);
        var options = TestBlocks.Options(PathIn(directory), store: store) with { DeltaCapacity = 0 };

        var thrown = Assert.ThrowsExactly<ArgumentException>(() => BlockFile.Create(options));

        Assert.AreEqual("layout", thrown.ParamName);
        Assert.IsFalse(store.Exists(PathIn(directory)));
    }

    [TestMethod]
    [DataRow("Short")]
    [DataRow("SlotCapacityAtTheIntegerLimit")]
    [DataRow("NameEntryCapacityPastTheMaximum")]
    [DataRow("DeltaCapacityAtTheIntegerLimit")]
    public void BuildAndInitialize_OverAMappingTheLayoutDoesNotFit_IsRefusedAndTheMappingAndNameAreReleased(string defect)
    {
        using var store = new MemoryBlockStore(new FakeTimeProvider());
        var directory = Path.Combine(Path.GetTempPath(), $"mftlib-layout-guard-{Guid.NewGuid():N}");
        store.PrepareDirectory(directory);
        var path = PathIn(directory);
        var options = TestBlocks.Options(path, store: store);
        var wanted = BlockLayout.TotalBlockBytes(options.SlotCapacity, options.NameEntryCapacity,
            options.DeltaCapacity, options.NamePoolCapacity, 0);
        options = defect switch
        {
            "SlotCapacityAtTheIntegerLimit" => options with { SlotCapacity = int.MaxValue },
            "NameEntryCapacityPastTheMaximum" => options with { NameEntryCapacity = BlockLayout.MaximumNameEntryCapacity + 1 },
            "DeltaCapacityAtTheIntegerLimit" => options with { DeltaCapacity = int.MaxValue },
            _ => options
        };
        var mappingLength = defect == "Short" ? wanted - BlockLayout.PageSize : wanted;
        var length = defect == "Short"
            ? mappingLength
            : BlockLayout.TotalBlockBytes(options.SlotCapacity, options.NameEntryCapacity,
                options.DeltaCapacity, options.NamePoolCapacity, 0);
        var (owner, view, file) = store.CreateMapping(path, mappingLength, deleteOnClose: false);

        Assert.ThrowsExactly<ArgumentException>(() => BlockFile.BuildAndInitialize(options, length, new BlockMappingParts(owner, view, file)));

        Assert.IsFalse(store.Exists(path));
        Assert.ThrowsExactly<ObjectDisposedException>(() => view.ReadByte(0));
    }
}
