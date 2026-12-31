namespace MFTLib.Index;

/// <summary>The region capacities of one block, or the minima a replacement must meet, where zero asks for nothing.</summary>
/// <param name="SlotCapacity">Record row slots.</param>
/// <param name="NameEntryCapacity">Allocatable name entries.</param>
/// <param name="NamePoolCapacity">Name pool bytes.</param>
/// <param name="DeltaCapacity">Allocatable posting delta entries.</param>
/// <param name="LinkCapacity">Link rows; zero is a block with no link region, such as every walk block.</param>
readonly record struct BlockCapacities(uint SlotCapacity, uint NameEntryCapacity, uint NamePoolCapacity,
    uint DeltaCapacity, uint LinkCapacity = 0)
{
    public BlockCapacities AtLeast(BlockCapacities minimum)
    {
        return new BlockCapacities(
            Math.Max(SlotCapacity, minimum.SlotCapacity),
            Math.Max(NameEntryCapacity, minimum.NameEntryCapacity),
            Math.Max(NamePoolCapacity, minimum.NamePoolCapacity),
            Math.Max(DeltaCapacity, minimum.DeltaCapacity),
            Math.Max(LinkCapacity, minimum.LinkCapacity));
    }
}
