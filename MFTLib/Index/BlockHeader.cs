using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MFTLib.Index;

/// <summary>
///     The single header page of a block, laid out explicitly so the on-disk bytes are
///     independent of the runtime's field packing. Field order matches the format
///     specification, which places each 64-bit field at an 8-byte aligned offset.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = BlockLayout.HeaderFieldBytes)]
struct BlockHeader
{
    /// <summary>Format magic used to recognize a MFTLib index block.</summary>
    [FieldOffset(0)] public uint Magic;
    /// <summary>On-disk block-format version.</summary>
    [FieldOffset(4)] public uint FormatVersion;
    /// <summary>Kind of producer that populated the block.</summary>
    [FieldOffset(8)] public ProducerKind ProducerKind;
    /// <summary>Completion and capacity exhaustion state published by the producer.</summary>
    [FieldOffset(12)] public BlockFlags Flags;
    /// <summary>All 64 bits the file system reports as the identity of the scanned volume; an open compares every bit.</summary>
    [FieldOffset(16)] public ulong VolumeSerial;

    /// <summary>UTC scan completion time as <see cref="DateTime.Ticks" />.</summary>
    [FieldOffset(24)] public long ScanTimestampTicks;
    /// <summary>Highest allocated row index plus one, including tombstones and empty gaps.</summary>
    [FieldOffset(32)] public uint RowCount;
    /// <summary>Total number of fixed-size row slots in the block.</summary>
    [FieldOffset(36)] public uint SlotCapacity;
    /// <summary>Number of bytes currently occupied in the name byte pool, alignment padding included.</summary>
    [FieldOffset(40)] public uint NamePoolUsed;
    /// <summary>Total capacity, in bytes, of the name byte pool.</summary>
    [FieldOffset(44)] public uint NamePoolCapacity;
    /// <summary>USN journal identifier captured for this block, or zero when no journal was read.</summary>
    [FieldOffset(48)] public ulong UsnJournalIdentifier;
    /// <summary>Next USN cursor captured for this block, or zero when no journal was read.</summary>
    [FieldOffset(56)] public long UsnNextUsn;
    /// <summary>
    ///     Monotonically increasing mutation generation, bumped once per journal batch that
    ///     changed at least one row: a reported create, delete, rename, or modification, or a
    ///     close record that changed a live row's attributes while preserving its scanned size and last-write observations. Header-only writes
    ///     leave it unchanged: every batch advances the journal checkpoint
    ///     (<see cref="UsnJournalIdentifier" /> and <see cref="UsnNextUsn" />), and a record no growth can
    ///     store (a record or parent number out of range, a region at its clamp, or a failed growth) sets the
    ///     capacity-exhausted flag without bumping the generation. A watch growth copies the generation unchanged.
    ///     Producer completion stamps 1 on a block no batch has mutated.
    /// </summary>
    [FieldOffset(64)] public ulong Generation;
    /// <summary>
    ///     Rows that are in use and not tombstoned. <see cref="RowCount" /> is the highest used
    ///     slot plus one, so on a block whose rows are dense by record number it counts free
    ///     slots and deleted files too. Maintained by <see cref="BlockWriter" />, the only writer
    ///     of rows, and published together with <see cref="LiveFileCount" /> as one 8-byte-aligned word.
    /// </summary>
    [FieldOffset(72)] public uint LiveRowCount;

    /// <summary>
    ///     The files among the rows <see cref="LiveRowCount" /> counts; one with several live names counts once. <see cref="BlockWriter" /> keeps it
    ///     in the high half of the 8-byte-aligned word at offset 72 beside <see cref="LiveRowCount" />, so both counts
    ///     are published and sampled together without a pass over the rows.
    /// </summary>
    [FieldOffset(76)] public uint LiveFileCount;
    /// <summary>Packed four-character consumer cache identity.</summary>
    [FieldOffset(80)] public uint CacheTagFourCc;
    /// <summary>Consumer-defined cache identity version.</summary>
    [FieldOffset(84)] public uint CacheTagVersion;
    /// <summary>
    ///     The library's identity for the options that shaped the rows: freed-record inclusion for an MFT
    ///     block, and the directory walk options for a walk block. See
    ///     <see cref="MFTLib.Index.ScanShape" />. A warm start rejects a block whose value differs from the requested one.
    /// </summary>
    [FieldOffset(88)] public ulong ScanShape;
    /// <summary>The walk producer's count of subtrees it could not enter; zero for an MFT block.</summary>
    [FieldOffset(96)] public uint AccessDeniedSubtreeCount;
    /// <summary>Published name entries, excluding reserved entry zero.</summary>
    [FieldOffset(100)] public uint NameEntryCount;
    /// <summary>Number of allocatable name entries, excluding reserved entry zero.</summary>
    [FieldOffset(104)] public uint NameEntryCapacity;
    /// <summary>Number of hash bucket heads: the layout's formula for <see cref="NameEntryCapacity" />.</summary>
    [FieldOffset(108)] public uint BucketCount;
    /// <summary>Names that existed when the posting base was built; names interned later appear only in delta chains.</summary>
    [FieldOffset(112)] public uint PostingBaseNameCount;
    /// <summary>Row indices held by the posting base: the sum of the base lists, at most <see cref="RowCount" /> plus <see cref="LinkRowCount" />.</summary>
    [FieldOffset(116)] public uint PostingBaseRowCount;
    /// <summary>Published delta entries, excluding reserved entry zero.</summary>
    [FieldOffset(120)] public uint DeltaEntryCount;
    /// <summary>Number of allocatable delta entries, excluding reserved entry zero.</summary>
    [FieldOffset(124)] public uint DeltaCapacity;
    /// <summary>
    ///     Row index of the indexed root. A walk block writes its configured starting
    ///     directory, which can be any directory, at row 0, so zero is the correct value there. An MFT block sets 5, the NTFS root directory
    ///     record, because record 0 is $MFT.
    /// </summary>
    [FieldOffset(128)] public uint RootRow;
    /// <summary>Number of link rows the block can hold; zero for a block with no link region.</summary>
    [FieldOffset(132)] public uint LinkCapacity;
    /// <summary>Highest used link row plus one, removed rows included.</summary>
    [FieldOffset(136)] public uint LinkRowCount;
    /// <summary>Row index of the newest removed link row, the head of the free chain; zero when none is free.</summary>
    [FieldOffset(140)] public uint FreeLinkRow;
    /// <summary>The crash note of the last hard-link journal record begun, in <see cref="LinkChangeNote" />'s stored form; zero for none.</summary>
    [FieldOffset(144)] public ulong LinkChangeNote;
    /// <summary>
    ///     The boot (<see cref="BootIdentity" />) under which a watch opened this block for link changes, or zero while
    ///     none has it open. An open under another boot rejects the block.
    /// </summary>
    [FieldOffset(152)] public ulong OpenBootIdentity;
    /// <summary>
    ///     Nonzero while one link add or remove is storing its rows, entries and chain. A process killed inside one
    ///     leaves it set, and validation rejects the block. Its own field, because a background flush sets
    ///     <see cref="Flags" /> while a watch changes links.
    /// </summary>
    [FieldOffset(160)] public uint LinkChangeInProgress;

    /// <summary>
    ///     Reads <see cref="LiveRowCount" /> and <see cref="LiveFileCount" /> as one 64-bit value. The pair sits at
    ///     8-byte-aligned offset 72 and MFTLib targets x64 only, so a concurrent status read never mixes counts from
    ///     before and after a journal write.
    /// </summary>
    internal static (uint LiveRowCount, uint LiveFileCount) ReadLiveCounts(ref readonly BlockHeader header)
    {
        var word = Volatile.Read(ref Unsafe.As<uint, ulong>(ref Unsafe.AsRef(in header).LiveRowCount));
        return ((uint)word, (uint)(word >> 32));
    }

    /// <summary>
    ///     Publishes <see cref="LiveRowCount" /> and <see cref="LiveFileCount" /> as one atomic 64-bit store so a
    ///     concurrent status read observes both counts from the same row transition.
    /// </summary>
    internal static void WriteLiveCounts(ref BlockHeader header, uint liveRowCount, uint liveFileCount)
    {
        var word = liveRowCount | ((ulong)liveFileCount << 32);
        Volatile.Write(ref Unsafe.As<uint, ulong>(ref header.LiveRowCount), word);
    }
    /// <summary>Consumer cache identity reconstructed from its on-disk fields.</summary>
    public readonly CacheTag CacheTag => CacheTag.FromStorage(CacheTagFourCc, CacheTagVersion);

    /// <summary>Journal cursor reconstructed from its on-disk identifier and next USN fields.</summary>
    public readonly UsnJournalCursor JournalCursor => new(UsnJournalIdentifier, UsnNextUsn);

    /// <summary>Determines whether the producer marked the block complete.</summary>
    public readonly bool IsComplete => (Flags & BlockFlags.Complete) != 0;

    /// <summary>Determines whether at least one change could not be stored in the block (<see cref="BlockFlags.CapacityExhausted" />).</summary>
    public readonly bool IsCapacityExhausted => (Flags & BlockFlags.CapacityExhausted) != 0;

    /// <summary>Determines whether every name of every file has a row (<see cref="BlockFlags.HoldsEveryName" />).</summary>
    public readonly bool HoldsEveryName => (Flags & BlockFlags.HoldsEveryName) != 0;

    /// <summary>Converts <see cref="ScanTimestampTicks" /> to a UTC <see cref="DateTime" />.</summary>
    public readonly DateTime ScanTimestampUtc => new(ScanTimestampTicks, DateTimeKind.Utc);

    /// <summary>
    ///     Decides whether a block file found on disk can be mapped and trusted. Order matters:
    ///     magic before version, because a file that is not a block at all would otherwise be
    ///     reported as a version mismatch.
    /// </summary>
    /// <param name="header">Header bytes read from the candidate block file.</param>
    /// <param name="expectedVolumeSerial">Serial number of the volume the caller intends to open.</param>
    /// <param name="fileLength">Candidate file length in bytes.</param>
    /// <returns>A validation result that explains whether the block is safe to use.</returns>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "BlockHeader is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    public static BlockValidationResult? Validate(in BlockHeader header, ulong expectedVolumeSerial, long fileLength)
    {
        if (header.Magic != BlockLayout.Magic)
        {
            return BlockValidationResult.WrongMagic;
        }

        if (header.FormatVersion != BlockLayout.FormatVersion)
        {
            return BlockValidationResult.WrongFormatVersion;
        }

        if (!header.IsComplete)
        {
            return BlockValidationResult.Incomplete;
        }

        if (header.VolumeSerial != expectedVolumeSerial)
        {
            return BlockValidationResult.WrongVolumeSerial;
        }

        if (!CacheTag.IsValidStorage(header.CacheTagFourCc))
        {
            return BlockValidationResult.WrongCacheTag;
        }

        return ValidateRegions(in header, fileLength);
    }

    /// <summary>
    ///     Decides whether a client-created section the broker opened by name can be written. The
    ///     header is shared with a less trusted process, so this runs on a private copy taken once,
    ///     and the copy it accepts is the only geometry the writer ever uses. A section is not yet
    ///     complete and names no volume the broker could check, so only its structure is validated:
    ///     magic, version, cursors within capacity, the bucket count for the entry capacity, and a
    ///     block size that exactly fills the mapped section.
    /// </summary>
    /// <param name="header">A private copy of the section's header.</param>
    /// <param name="mappedLength">Length, in bytes, of the broker's view of the whole section.</param>
    /// <returns>A validation result that explains why the section cannot be written, or null.</returns>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "BlockHeader is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    public static BlockValidationResult? ValidateSection(in BlockHeader header, long mappedLength)
    {
        if (header.Magic != BlockLayout.Magic)
        {
            return BlockValidationResult.WrongMagic;
        }

        if (header.FormatVersion != BlockLayout.FormatVersion)
        {
            return BlockValidationResult.WrongFormatVersion;
        }

        if (!HasConsistentGeometry(in header))
        {
            return BlockValidationResult.InconsistentRegions;
        }

        if (!HasValidNameRegions(in header))
        {
            return BlockValidationResult.InvalidNameDescriptor;
        }

        var required = BlockLayout.TotalBlockBytes(header.SlotCapacity, header.NameEntryCapacity, header.DeltaCapacity,
            header.NamePoolCapacity, header.LinkCapacity);
        return mappedLength != required ? BlockValidationResult.InconsistentRegions : null;
    }

    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "BlockHeader is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    static BlockValidationResult? ValidateRegions(in BlockHeader header, long fileLength)
    {
        if (!HasConsistentGeometry(in header) || header.RootRow >= header.RowCount)
        {
            return BlockValidationResult.InconsistentRegions;
        }

        if (!HasValidNameRegions(in header))
        {
            return BlockValidationResult.InvalidNameDescriptor;
        }

        // ScanTimestampUtc throws on any other value. A section is validated before completion stamps the time.
        if (header.ScanTimestampTicks < DateTime.MinValue.Ticks || header.ScanTimestampTicks > DateTime.MaxValue.Ticks)
        {
            return BlockValidationResult.InconsistentRegions;
        }

        var required = BlockLayout.TotalBlockBytes(header.SlotCapacity, header.NameEntryCapacity, header.DeltaCapacity,
            header.NamePoolCapacity, header.LinkCapacity);
        return fileLength < required ? BlockValidationResult.InconsistentRegions : null;
    }

    /// <summary>
    ///     The constant-cost name-region checks that run at open: counts within capacities, the bucket count the
    ///     formula gives for the entry capacity, and at least one pool byte per published entry. Entry contents are
    ///     checked lazily when a name is read.
    /// </summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "BlockHeader is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    static bool HasValidNameRegions(in BlockHeader header)
    {
        return header.NameEntryCount <= header.NameEntryCapacity && header.NamePoolUsed <= header.NamePoolCapacity &&
               header.BucketCount == BlockLayout.ComputeBucketCount(header.NameEntryCapacity) &&
               header.NamePoolUsed >= header.NameEntryCount;
    }

    /// <summary>
    ///     Capacities within their bounds, row cursor within the slot capacity, link cursors within the link capacity
    ///     with no link change cut short, and posting cursors within their capacities. Region offsets are derived from the capacities and not stored, so the total size check covers them.
    /// </summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "BlockHeader is explicit-layout and intentionally mutable for field-by-field disk mapping; the in-parameter signature is spec-mandated.")]
    static bool HasConsistentGeometry(in BlockHeader header)
    {
        return header.SlotCapacity < int.MaxValue && header.NameEntryCapacity <= BlockLayout.MaximumNameEntryCapacity &&
               header.DeltaCapacity is >= 1 and < int.MaxValue &&
               header.RowCount <= header.SlotCapacity &&
               header.PostingBaseNameCount <= header.NameEntryCount &&
               LinkLayout.HasConsistentCursors(in header) && header.LinkChangeInProgress == 0 &&
               header.PostingBaseRowCount <= (ulong)header.RowCount + header.LinkRowCount &&
               header.DeltaEntryCount <= header.DeltaCapacity;
    }
}
