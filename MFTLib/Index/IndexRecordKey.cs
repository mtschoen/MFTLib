namespace MFTLib.Index;

/// <summary>
///     Keys one file incarnation on one root. For an MFT block, <see cref="RecordNumber" /> and
///     <see cref="SequenceNumber" /> form the NTFS file reference captured when the handle was created.
///     For an enumeration block there is no NTFS sequence number: <see cref="SequenceNumber" /> is zero,
///     <see cref="RecordNumber" /> is the row index assigned in traversal order, and the key holds only
///     within one scan. <see cref="ProducerKind" /> says which meaning applies.
/// </summary>
public readonly record struct IndexRecordKey
{
    /// <summary>Identifies the row's root independently of its record number; default keys are rejected.</summary>
    public required RootKey Root { get; init => field = value.Validated(); }

    /// <summary>Gets the NTFS record number, or the scan-local row index for an enumeration block.</summary>
    public required ulong RecordNumber { get; init; }

    /// <summary>Identifies whether the row came from the MFT or a directory enumeration.</summary>
    public required ProducerKind ProducerKind { get; init; }

    /// <summary>Gets the NTFS sequence number captured with the handle, or zero for an enumeration row.</summary>
    public required ushort SequenceNumber { get; init; }
}
