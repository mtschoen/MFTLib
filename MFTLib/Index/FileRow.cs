using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MFTLib.Index;

/// <summary>
///     One 32-byte row in the row region. Rows are dense by record number, so row i is
///     record i and no lookup table exists. Explicit layout keeps the on-disk bytes fixed.
///     The name identifier, a reserved half-word, and flags sit together at byte offset 8 so they form a
///     single 8-byte aligned descriptor word: the row region starts at
///     <see cref="BlockLayout.RowRegionOffset" /> and rows are <see cref="BlockLayout.RowBytes" />
///     apart, both multiples of 8, so byte 8 of every row is 8-byte aligned. That lets a rename
///     publish a new name with one atomic store instead of two independent ones. The identifier names an
///     interned entry in the block's name pool; entry zero is reserved and means no name.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = BlockLayout.RowBytes)]
struct FileRow
{
    internal const RowFlags DeletedFlags = RowFlags.Tombstone | RowFlags.DeletePending;

    /// <summary>Row index of the parent directory. The volume root points at itself.</summary>
    [FieldOffset(0)] public uint ParentRow;

    /// <summary>File attributes with the Win32 directory bit derived from <see cref="RowFlags.Directory" />.</summary>
    [FieldOffset(4)] public uint Attributes;

    /// <summary>Identifier of the interned name entry. Low half of the descriptor word.</summary>
    [FieldOffset(8)] public uint NameId;

    /// <summary>Reserved; written as zero.</summary>
    [FieldOffset(12)] public ushort Reserved;

    /// <summary>Per-row state flags.</summary>
    [FieldOffset(14)] public RowFlags Flags;

    /// <summary>Last observed bytes, or zero for directories and rows without an observation.</summary>
    [FieldOffset(16)] public long Size;

    /// <summary>Last-write time as UTC <see cref="DateTime.Ticks" />. Zero when the last-write time is unknown.</summary>
    [FieldOffset(24)] public long ModifiedTicks;

    /// <summary>Determines whether this slot contains a live or tombstoned row.</summary>
    public readonly bool IsInUse => (Flags & RowFlags.InUse) != 0;

    /// <summary>Determines whether this row is in use and neither deleted nor delete-pending.</summary>
    public readonly bool IsLive => IsLiveFlags(Flags);

    /// <summary>Determines whether <paramref name="flags" /> describe a row that is in use and neither deleted nor delete-pending.</summary>
    internal static bool IsLiveFlags(RowFlags flags) => (flags & RowFlags.InUse) != 0 && (flags & DeletedFlags) == 0;

    /// <summary>Determines whether this row represents a directory.</summary>
    public readonly bool IsDirectory => (Flags & RowFlags.Directory) != 0;

    internal static uint ProjectAttributes(uint attributes, RowFlags flags) =>
        (flags & RowFlags.Directory) != 0
            ? attributes | (uint)FileAttributes.Directory
            : attributes & ~(uint)FileAttributes.Directory;

    /// <summary>Determines whether this row was deleted or is delete-pending.</summary>
    public readonly bool IsDeleted => (Flags & DeletedFlags) != 0;

    /// <summary>Determines whether <see cref="Size" /> is known.</summary>
    public readonly bool SizeKnown => (Flags & RowFlags.SizeUnknown) == 0;

    public readonly long KnownSizeOrZero => SizeKnown ? Size : 0;

    /// <summary>Read both size flags together to distinguish an invalidated zero from no observation.</summary>
    public readonly long? LastObservedSize =>
        (Flags & (RowFlags.SizeUnknown | RowFlags.SizeEstimate)) == RowFlags.SizeUnknown ? null : Size;

    /// <summary>Determines whether <see cref="ModifiedTicks" /> is a file system observation.</summary>
    public readonly bool LastWriteTimeKnown => (Flags & RowFlags.LastWriteTimeUnknown) == 0;

    /// <summary>Determines whether the walk skipped this directory's subtree after an access denial.</summary>
    public readonly bool SubtreeSkipped => (Flags & RowFlags.SubtreeSkipped) != 0;

    /// <summary>
    ///     Converts <see cref="ModifiedTicks" /> to a UTC <see cref="DateTime" />, or <see cref="DateTime.MinValue" />
    ///     when the last-write time is unknown.
    /// </summary>
    public readonly DateTime ModifiedUtc => LastWriteTimeKnown ? new(ModifiedTicks, DateTimeKind.Utc) : DateTime.MinValue;

    /// <summary>
    ///     Reads the name identifier, reserved bits, and flags as one 64-bit value. The read is atomic
    ///     because the word is 8-byte aligned and MFTLib targets x64 only, where ECMA-335
    ///     guarantees that aligned reads and writes no wider than a native word are atomic.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Single writer, many readers. Exactly one thread mutates a given block, so a reader
    ///         never has to resolve competing writes; it only has to avoid observing half of one.
    ///     </para>
    ///     <para>
    ///         The exact invariant, which is narrower than "read everything through here": the
    ///         name identifier and the flags must come from one call to this method on a live
    ///         block. Never pair a direct <see cref="NameId" /> read with a direct
    ///         <see cref="Flags" /> read, because two separate field reads can straddle
    ///         a concurrent rename and pair a new name with old flags. That is the torn read
    ///         this layout exists to prevent.
    ///     </para>
    ///     <para>
    ///         The flags may be read alone, and the scan loops do exactly that through
    ///         <see cref="IsInUse" />, <see cref="IsDirectory" />, <see cref="IsDeleted" />,
    ///         <see cref="SizeKnown" /> and <see cref="SubtreeSkipped" />. The field is 2-byte
    ///         aligned so it cannot tear on its own, and pairing such a read with a separate name
    ///         read is safe because the name pool is append-only: a view built from a descriptor
    ///         that is one rename stale still points at a valid, immutable entry. Routing the
    ///         predicates through this method would cost a 64-bit read plus three shifts per row
    ///         on the hottest loop in the library and buy no correctness.
    ///     </para>
    ///     <para>
    ///         Writes have no such latitude: every write goes through
    ///         <see cref="WriteDescriptorWord" />, including one that only means to change flags.
    ///     </para>
    /// </remarks>
    internal static ulong ReadDescriptorWord(ref readonly FileRow row)
    {
        return Volatile.Read(ref Unsafe.As<uint, ulong>(ref Unsafe.AsRef(in row).NameId));
    }

    /// <summary>
    ///     Publishes the name identifier and flags as one atomic store, clearing the reserved bits, so a concurrent
    ///     reader observes the whole descriptor before the change or the whole descriptor after
    ///     it. Callers that only mean to change the flags must still round-trip the identifier
    ///     through here, otherwise a flags update would tear against a rename. The layout
    ///     is little-endian, matching the on-disk block format.
    /// </summary>
    internal static void WriteDescriptorWord(ref FileRow row, uint nameId, RowFlags flags)
    {
        var word = nameId | ((ulong)(ushort)flags << 48);
        Volatile.Write(ref Unsafe.As<uint, ulong>(ref row.NameId), word);
    }

    internal static uint DescriptorNameId(ulong descriptorWord)
    {
        return (uint)descriptorWord;
    }

    /// <summary>The reserved half-word of a descriptor word; zero in every well-formed row.</summary>
    internal static ushort DescriptorReservedBits(ulong descriptorWord)
    {
        return (ushort)(descriptorWord >> 32);
    }

    internal static RowFlags DescriptorFlags(ulong descriptorWord)
    {
        return (RowFlags)(ushort)(descriptorWord >> 48);
    }
}
