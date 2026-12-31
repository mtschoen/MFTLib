using System.Buffers;
using System.Runtime.CompilerServices;
using MFTLib.NativeInterop;

namespace MFTLib;

/// <summary>One synthetic hard link to pack into an <see cref="MftParsedSlice" />.</summary>
readonly record struct MftSyntheticLink(
    ulong RecordNumber,
    ushort SequenceNumber,
    ulong ParentRecordNumber,
    ushort ParentSequenceNumber,
    string FileName);

/// <summary>
///     One parsed slice in the native layout: packed <c>MftCompactEntry</c> rows and the UTF-16 units their string
///     offsets count from. A scan also delivers slices with no rows that carry packed
///     <c>MftCompactLink</c>s, or the extension data sizes. The arrays are pooled and may be longer than the counts;
///     <see cref="Return" /> gives them back once the slice is written.
/// </summary>
sealed class MftParsedSlice
{
    MftParsedSlice(int entryCount, int stringUnits)
    {
        EntryCount = entryCount;
        StringUnits = stringUnits;
        Entries = ArrayPool<byte>.Shared.Rent(Math.Max(entryCount * (int)MFTLibNative.NativeCompactEntrySize, 1));
        Strings = ArrayPool<char>.Shared.Rent(Math.Max(stringUnits, 1));
    }

    internal byte[] Entries { get; }

    internal char[] Strings { get; }

    internal int EntryCount { get; }

    internal int StringUnits { get; }

    /// <summary>The packed links, <see cref="LinkCount" /> of them; their string offsets count in <see cref="Strings" />.</summary>
    internal byte[] Links { get; private init; } = [];

    internal int LinkCount { get; private init; }

    /// <summary>The sizes extension records carry, on the slice that precedes the links read from them; else null.</summary>
    internal MftExtensionDataSize[]? ExtensionDataSizes { get; private init; }

    internal static MftParsedSlice ForExtensionDataSizes(MftExtensionDataSize[] sizes) =>
        new(0, 0) { ExtensionDataSizes = sizes };

    /// <summary>Copies the links the native parse handed its sink, which are valid only during that call.</summary>
    /// <exception cref="InvalidOperationException">The native link stride is not the one this library reads.</exception>
    internal static unsafe MftParsedSlice CopyLinksFromNative(byte* links, ulong linkCount, uint linkStride,
        ushort* strings, ulong stringUnits)
    {
        if (linkStride != MFTLibNative.NativeCompactLinkSize)
        {
            throw new InvalidOperationException(
                $"MFTLib managed/native ABI mismatch: managed expects link stride {MFTLibNative.NativeCompactLinkSize}, native reports {linkStride}.");
        }

        var count = checked((int)linkCount);
        var bytes = checked(count * (int)MFTLibNative.NativeCompactLinkSize);
        var slice = new MftParsedSlice(0, checked((int)stringUnits))
        {
            Links = ArrayPool<byte>.Shared.Rent(bytes),
            LinkCount = count
        };
        new ReadOnlySpan<byte>(links, bytes).CopyTo(slice.Links);
        new ReadOnlySpan<char>(strings, slice.StringUnits).CopyTo(slice.Strings);
        return slice;
    }

    /// <summary>Copies a slice the native parse handed its sink, which is valid only during that call.</summary>
    internal static unsafe MftParsedSlice CopyFromNative(byte* entries, ulong entryCount, ushort* strings,
        ulong stringUnits)
    {
        var slice = new MftParsedSlice(checked((int)entryCount), checked((int)stringUnits));
        new ReadOnlySpan<byte>(entries, checked(slice.EntryCount * (int)MFTLibNative.NativeCompactEntrySize))
            .CopyTo(slice.Entries);
        new ReadOnlySpan<char>(strings, slice.StringUnits).CopyTo(slice.Strings);
        return slice;
    }

    /// <summary>
    ///     Packs materialized records into the native layout, so a source of records is written by the same writer as
    ///     a native parse. Every field round-trips: reading the packed entry back gives the record.
    /// </summary>
    /// <exception cref="ArgumentException">A name is longer than a packed entry's 16-bit name length.</exception>
    internal static MftParsedSlice Pack(IReadOnlyList<MftRecord> records)
    {
        var stringUnits = 0;
        foreach (var record in records)
        {
            if (record.FileName.Length > ushort.MaxValue)
            {
                throw new ArgumentException($"Record {record.RecordNumber} has a name longer than {ushort.MaxValue} units.",
                    nameof(records));
            }

            stringUnits += record.FileName.Length;
        }

        var slice = new MftParsedSlice(records.Count, stringUnits);
        var stringOffset = 0;
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            var row = slice.Entries.AsSpan(index * (int)MFTLibNative.NativeCompactEntrySize);
            Unsafe.WriteUnaligned(ref row[0], record.RecordNumber);
            Unsafe.WriteUnaligned(ref row[8], record.ParentRecordNumber);
            Unsafe.WriteUnaligned(ref row[16], (ulong)stringOffset);
            Unsafe.WriteUnaligned(ref row[24], (uint)record.FileAttributes);
            Unsafe.WriteUnaligned(ref row[28], record.Flags);
            Unsafe.WriteUnaligned(ref row[30], (ushort)record.FileName.Length);
            Unsafe.WriteUnaligned(ref row[32], record.Size);
            Unsafe.WriteUnaligned(ref row[40], record.ModifiedFileTime);
            Unsafe.WriteUnaligned(ref row[48], record.SequenceNumber);
            Unsafe.WriteUnaligned(ref row[50], record.ParentSequenceNumber);
            record.FileName.CopyTo(slice.Strings.AsSpan(stringOffset));
            stringOffset += record.FileName.Length;
        }

        return slice;
    }

    /// <summary>Packs synthetic hard links into the native 30-byte <c>MftCompactLink</c> layout.</summary>
    internal static MftParsedSlice PackLinks(IReadOnlyList<MftSyntheticLink> links)
    {
        var stringUnits = 0;
        foreach (var link in links)
        {
            if (link.FileName.Length > ushort.MaxValue)
            {
                throw new ArgumentException($"Link on record {link.RecordNumber} exceeds {ushort.MaxValue} UTF-16 units.",
                    nameof(links));
            }

            stringUnits += link.FileName.Length;
        }

        var bytes = checked(links.Count * (int)MFTLibNative.NativeCompactLinkSize);
        var slice = new MftParsedSlice(0, stringUnits)
        {
            Links = ArrayPool<byte>.Shared.Rent(Math.Max(bytes, 1)),
            LinkCount = links.Count
        };
        var stringOffset = 0;
        for (var index = 0; index < links.Count; index++)
        {
            var link = links[index];
            var row = slice.Links.AsSpan(index * (int)MFTLibNative.NativeCompactLinkSize);
            Unsafe.WriteUnaligned(ref row[0], link.RecordNumber);
            Unsafe.WriteUnaligned(ref row[8], link.ParentRecordNumber);
            Unsafe.WriteUnaligned(ref row[16], (ulong)stringOffset);
            Unsafe.WriteUnaligned(ref row[24], (ushort)link.FileName.Length);
            Unsafe.WriteUnaligned(ref row[26], link.SequenceNumber);
            Unsafe.WriteUnaligned(ref row[28], link.ParentSequenceNumber);
            link.FileName.CopyTo(slice.Strings.AsSpan(stringOffset));
            stringOffset += link.FileName.Length;
        }

        return slice;
    }

    internal void Return()
    {
        ArrayPool<byte>.Shared.Return(Entries);
        ArrayPool<char>.Shared.Return(Strings);
        if (LinkCount > 0)
        {
            ArrayPool<byte>.Shared.Return(Links);
        }
    }
}
