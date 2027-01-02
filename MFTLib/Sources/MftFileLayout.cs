using System.Buffers.Binary;
using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.NativeInterop;

namespace MFTLib;

/// <summary>Why a layout supplies no usable list. Only a matching journal delete proves disappearance.</summary>
enum FileLayoutMiss
{
    FileNotFound,
    EndOfFile,
    NoEntry,
    ReusedRecord,
    NoNames,
    DosOnly
}

readonly record struct FileLayoutResult(FileLinksAnswer? Answer, FileLayoutMiss? Miss = null,
    ulong? ReturnedReference = null)
{
    internal long? LogicalSize { get; init; }
}

/// <summary>Reads a file's names, last USN and unnamed data size together on the borrowed volume handle.</summary>
sealed class MftFileLayout(SafeHandle handle)
{
    const int MaximumBytes = 1024 * 1024;
    const int FileHeader = 40;
    const int NameHeader = 24;
    const int StreamHeader = 48;
    const int UsnOffset = 48;
    const ulong RecordMask = (1UL << 48) - 1;
    const uint InsufficientBuffer = 122;
    const uint MoreData = 234;
    const uint FileNotFound = 2;
    const uint EndOfFile = 38;
    byte[] _buffer = new byte[64 * 1024];

    internal unsafe FileLayoutResult Query(ulong reference, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint error;
            uint length;
            fixed (byte* buffer = _buffer)
            {
                error = MFTLibNative.QueryMftFileLayout(handle, reference, buffer, (uint)_buffer.Length, out length);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (error is FileNotFound or EndOfFile)
            {
                return new(null, error == FileNotFound ? FileLayoutMiss.FileNotFound : FileLayoutMiss.EndOfFile);
            }
            if (error is InsufficientBuffer or MoreData && _buffer.Length < MaximumBytes)
            {
                _buffer = new byte[_buffer.Length * 2];
                continue;
            }
            if (error != 0)
            {
                throw new IOException($"FSCTL_QUERY_FILE_LAYOUT for 0x{reference:X16}: Windows error {error}, buffer {_buffer.Length} bytes.");
            }
            Require(length <= _buffer.Length, reference, "returned length exceeds the buffer");
            return Decode(_buffer.AsSpan(0, (int)length), reference, cancellationToken);
        }
    }

    // Layout relative offsets are pinned against winioctl.h in mft.file_layout.cpp.
    static FileLayoutResult Decode(ReadOnlySpan<byte> bytes, ulong reference, CancellationToken cancellationToken)
    {
        Require(bytes.Length >= 16, reference, "truncated output header");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (count == 0)
        {
            return new(null, FileLayoutMiss.NoEntry);
        }
        Require(count == 1, reference, "multiple file entries for a single reference");
        var first = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
        Require(first >= 16 && first <= bytes.Length - FileHeader, reference, "invalid FirstFileOffset or truncated file header");
        var file = bytes[first..];
        var returned = BinaryPrimitives.ReadUInt64LittleEndian(file[16..]);
        Require((returned & RecordMask) == (reference & RecordMask), reference, "wrong record number", returned);
        Require(BinaryPrimitives.ReadUInt32LittleEndian(file[4..]) == 0, reference, "unexpected NextFileOffset", returned);
        var information = ReadInformation(file, reference, returned);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(file[24..]);
        var names = ReadNames(file, offset, information, reference, returned, cancellationToken);
        var size = ReadSize(file, offset, information, reference, returned, cancellationToken);
        if (returned != reference)
        {
            return new(null, FileLayoutMiss.ReusedRecord, returned);
        }
        if (names.Count == 0)
        {
            return new(null, offset == 0 ? FileLayoutMiss.NoNames : FileLayoutMiss.DosOnly) { LogicalSize = size };
        }
        Require(information.Start != 0, reference, "missing ExtraInfoOffset: names have no USN");
        return new(new FileLinksAnswer(names, information.Usn)) { LogicalSize = size };
    }

    readonly record struct FileInformation(int Start, int End, long Usn);

    static FileInformation ReadInformation(ReadOnlySpan<byte> file, ulong reference, ulong returned)
    {
        var start = BinaryPrimitives.ReadInt32LittleEndian(file[32..]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(file[36..]);
        if (start == 0)
        {
            Require(length == 0, reference, "ExtraInfoLength without ExtraInfoOffset", returned);
            return default;
        }

        // winioctl.h: a zero length with a nonzero offset guarantees fields through Usn.
        const int throughUsn = UsnOffset + sizeof(long);
        length = length == 0 ? throughUsn : length;
        Require(start >= FileHeader && start <= file.Length, reference, "invalid ExtraInfoOffset", returned);
        Require(length >= throughUsn && length <= file.Length - start, reference, "invalid ExtraInfoLength or truncated USN", returned);
        var usn = BinaryPrimitives.ReadInt64LittleEndian(file[(start + UsnOffset)..]);
        Require(usn >= 0 && usn < long.MaxValue, reference, "invalid USN for an exclusive journal cursor", returned);
        return new(start, start + length, usn);
    }

    static HashSet<FileLinkName> ReadNames(ReadOnlySpan<byte> file, int offset, FileInformation information,
        ulong reference, ulong returned, CancellationToken cancellationToken)
    {
        var names = new HashSet<FileLinkName>();
        while (offset != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(offset >= FileHeader && offset <= file.Length - NameHeader, reference, "name header outside file entry", returned);
            var entry = file[offset..];
            var length = BinaryPrimitives.ReadInt32LittleEndian(entry[16..]);
            Require(length is > 0 and <= 510 && length % 2 == 0, reference, "invalid UTF-16 FileNameLength", returned);
            Require(length <= entry.Length - NameHeader, reference, "truncated name text", returned);
            Require(offset >= information.End || offset + NameHeader + length <= information.Start,
                reference, "name overlaps extra information", returned);
            if (BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) != 2)
            {
                var parent = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]) & RecordMask;
                var name = new string(MemoryMarshal.Cast<byte, char>(entry.Slice(NameHeader, length)));
                names.Add(new FileLinkName(parent, name));
                Require(names.Count <= 1024, reference, "more than 1024 distinct non-DOS names", returned);
            }
            var next = BinaryPrimitives.ReadInt32LittleEndian(entry);
            if (next == 0)
            {
                break;
            }
            Require(next >= NameHeader + length && next <= entry.Length - NameHeader, reference, "invalid NextNameOffset", returned);
            offset += next;
        }
        return names;
    }

    static long? ReadSize(ReadOnlySpan<byte> file, int nameOffset, FileInformation information,
        ulong reference, ulong returned, CancellationToken cancellationToken)
    {
        const uint dataAttribute = 0x80;
        var isDirectory = (BinaryPrimitives.ReadUInt32LittleEndian(file[12..]) & (uint)FileAttributes.Directory) != 0;
        var offset = BinaryPrimitives.ReadInt32LittleEndian(file[28..]);
        long? size = null;
        while (offset != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(offset >= FileHeader && offset <= file.Length - StreamHeader, reference, "stream header outside file entry", returned);
            // The validated name chain and the stream chain both advance through the buffer.
            while (nameOffset != 0 && nameOffset <= offset)
            {
                var name = file[nameOffset..];
                var nameLength = BinaryPrimitives.ReadInt32LittleEndian(name[16..]);
                Require(nameOffset + NameHeader + nameLength <= offset, reference, "stream overlaps a name", returned);
                var nextName = BinaryPrimitives.ReadInt32LittleEndian(name);
                nameOffset = nextName == 0 ? 0 : nameOffset + nextName;
            }
            Require(offset >= information.End || offset + StreamHeader <= information.Start,
                reference, "stream overlaps extra information", returned);
            Require(nameOffset == 0 || offset + StreamHeader <= nameOffset, reference, "stream overlaps a name", returned);

            var stream = file[offset..];
            var length = BinaryPrimitives.ReadInt32LittleEndian(stream[44..]);
            Require(length >= 0 && length % 2 == 0, reference, "invalid UTF-16 StreamIdentifierLength", returned);
            Require(length <= stream.Length - StreamHeader, reference, "truncated stream identifier", returned);
            var end = offset + StreamHeader + length;
            Require(offset >= information.End || end <= information.Start, reference, "stream overlaps extra information", returned);
            Require(nameOffset == 0 || end <= nameOffset, reference, "stream overlaps a name", returned);

            if (length == 0 && BinaryPrimitives.ReadUInt32LittleEndian(stream[36..]) == dataAttribute)
            {
                Require(size is null, reference, "duplicate unnamed data stream", returned);
                size = BinaryPrimitives.ReadInt64LittleEndian(stream[24..]);
                Require(size >= 0, reference, "negative EndOfFile for unnamed data stream", returned);
            }
            var next = BinaryPrimitives.ReadInt32LittleEndian(stream[4..]);
            if (next == 0)
            {
                break;
            }
            Require(next >= StreamHeader + length && next <= stream.Length - StreamHeader, reference, "invalid NextStreamOffset", returned);
            offset += next;
        }
        return isDirectory ? null : size;
    }

    static void Require(bool valid, ulong reference, string rule, ulong? returned = null)
    {
        if (!valid)
        {
            var mismatch = returned is { } actual && actual != reference ? $", returned 0x{actual:X16}" : "";
            throw new InvalidDataException($"NTFS layout for 0x{reference:X16}{mismatch}: {rule}.");
        }
    }
}
