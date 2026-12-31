using MFTLib.Index;

namespace MFTLib;

/// <summary>One further name of a scanned file: a link beyond the one the file's row carries.</summary>
/// <param name="RecordNumber">The file's record number, which is also the slot of its row.</param>
/// <param name="SequenceNumber">The file's sequence number, the one its row records.</param>
/// <param name="ParentRecordNumber">The record number of the directory that holds this name.</param>
readonly record struct MftScannedLink(uint RecordNumber, ushort SequenceNumber, uint ParentRecordNumber);

/// <summary>Takes the further names of a scan's files, to add a link row for each.</summary>
interface IMftLinkRowSink
{
    /// <summary>
    ///     Adds a row for one further name of a file whose row the scan has written, in use and with its final data:
    ///     the new row takes the file's data from it. Each name of a file arrives once, on the writing thread.
    /// </summary>
    /// <param name="writer">The writer of the block being filled.</param>
    /// <param name="access">The writer's open access scope on that block.</param>
    /// <param name="link">The file and the directory that holds the name.</param>
    /// <param name="name">The name, valid only during the call.</param>
    /// <returns>
    ///     <see cref="WriteRefusal.None" /> when the link was kept; otherwise the region that had no room, and the
    ///     scan counts the name as skipped.
    /// </returns>
    WriteRefusal TryAddLink(BlockWriter writer, BlockAccessScope access, in MftScannedLink link,
        ReadOnlySpan<char> name);
}

/// <summary>Copies the completed record's metadata into each additional name's row.</summary>
sealed class MftBlockLinkSink : IMftLinkRowSink
{
    internal static MftBlockLinkSink Instance { get; } = new();

    public WriteRefusal TryAddLink(BlockWriter writer, BlockAccessScope access, in MftScannedLink link,
        ReadOnlySpan<char> name)
    {
        access.Validate(writer.Block);
        ref var row = ref writer.Block.RowAt(link.RecordNumber);
        var columns = new RowColumns(link.ParentRecordNumber, row.Flags, row.Attributes, row.Size,
            row.ModifiedTicks, writer.Block.FileSequenceAt(link.RecordNumber));
        return writer.TryAddLinkRow(link.RecordNumber, name, in columns, out _);
    }
}
