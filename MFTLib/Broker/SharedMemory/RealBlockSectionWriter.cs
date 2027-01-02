using System.Runtime.Versioning;
using MFTLib.Index;

namespace MFTLib;

/// <summary>Opens a client-created named block section and streams its base rows and link plan to the client.</summary>
sealed class RealBlockSectionWriter : IBlockSectionWriter
{
    /// <summary>Opens the named section, which only Windows supports, and writes the scan into it.</summary>
    [SupportedOSPlatform("windows")]
    public BlockWriteResult Write(
        BlockSectionTarget target, UsnJournalCursor cursor, IMftSliceSource source,
        MftScanOptions scanOptions, BlockWriteReporting reporting, CancellationToken cancellationToken)
    {
        using var block = NamedBlockSection.OpenExisting(target.SectionName, target.DeleteOnClose);
        return MftBlockScan.WriteToBrokerBlock(block, cursor, source, scanOptions, reporting, cancellationToken);
    }
}
