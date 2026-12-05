using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

public enum BlockRejectionKind
{
    WrongMagic,
    NextFormatVersion,
    MissingCompleteFlag,
    WrongVolumeSerial
}

/// <summary>The corruption-to-result rows both the header validator and <see cref="BlockFile.Open" /> must agree on.</summary>
static class BlockRejections
{
    public static IEnumerable<object[]> Rows { get; } =
        Enum.GetValues<BlockRejectionKind>().Select(kind => new object[] { kind }).ToArray();

    public static BlockValidationResult ExpectedResult(BlockRejectionKind kind) => kind switch
    {
        BlockRejectionKind.WrongMagic => BlockValidationResult.WrongMagic,
        BlockRejectionKind.NextFormatVersion => BlockValidationResult.WrongFormatVersion,
        BlockRejectionKind.MissingCompleteFlag => BlockValidationResult.Incomplete,
        _ => BlockValidationResult.WrongVolumeSerial
    };

    public static void Corrupt(ref BlockHeader header, BlockRejectionKind kind)
    {
        switch (kind)
        {
            case BlockRejectionKind.WrongMagic:
                header.Magic = 0x11111111;
                break;
            case BlockRejectionKind.NextFormatVersion:
                header.FormatVersion = BlockLayout.FormatVersion + 1;
                break;
            case BlockRejectionKind.MissingCompleteFlag:
                header.Flags = BlockFlags.None;
                break;
        }
    }

    /// <summary>The serial a caller asks for: the block's own, except the one row that asks for a different volume.</summary>
    public static ulong RequestedSerial(ulong blockSerial, BlockRejectionKind kind) =>
        kind == BlockRejectionKind.WrongVolumeSerial ? blockSerial + 1 : blockSerial;
}
