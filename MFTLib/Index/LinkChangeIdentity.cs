namespace MFTLib.Index;

/// <summary>
///     Pairs a view's <see cref="MFTLib.Index.RootBlock" /> with the file reference captured when a
///     <see cref="FileChange" /> is minted on a link row, so <see cref="FileEntry.RecordKey" /> on the change's handle
///     stays readable after another link reuses the link row's slot.
/// </summary>
sealed class LinkChangeIdentity(RootBlock rootBlock, uint recordNumber, ushort sequenceNumber)
{
    public RootBlock RootBlock { get; } = rootBlock;

    public uint RecordNumber { get; } = recordNumber;

    public ushort SequenceNumber { get; } = sequenceNumber;
}
