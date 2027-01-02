using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace MFTLib.Tests.TestSupport;

// The links of one file, as FSCTL_QUERY_FILE_LAYOUT answers them for one file reference.
sealed partial class MountedMftFake
{
    const uint QueryFileLayout = 0x00090277;
    const int LayoutHeaderBytes = 16;
    const int LayoutFileBytes = 40;
    const int LayoutNameHeaderBytes = 24;

    /// <summary>The file reference and buffer size of every link query, in call order.</summary>
    internal List<(ulong FileReference, uint BufferBytes)> LinkQueries { get; } = [];

    internal long LastUsn { get; init; } = 1111;

    internal byte[]? LayoutAnswer { get; init; }

    /// <summary>The error every link query fails with; zero answers it.</summary>
    internal uint LinkQueryError { get; init; }

    /// <summary>The smallest buffer a link query is answered into, as for a file with that much to say.</summary>
    internal uint LinkBufferBytesNeeded { get; init; }

    internal uint ShortBufferError { get; init; } = 122;

    /// <summary>Corrupts the answer of a link query before it is returned; the result is the length it reports.</summary>
    internal Func<byte[], int>? CorruptLinkAnswer { get; init; }

    uint AnswerFileLayout(IntPtr input, IntPtr output, uint outputSize, out uint returned)
    {
        const uint handleEndOfFile = 38;
        const uint insufficientBuffer = 122;
        const uint invalidParameter = 87;
        const int restartNamesStreamsAndExtraInfo = 0x37;
        const int filterByFileReference = 2;
        returned = 0;
        var reference = (ulong)Marshal.ReadInt64(input, 16);
        LinkQueries.Add((reference, outputSize));
        if (Marshal.ReadInt32(input) != 1 || Marshal.ReadInt32(input, 4) != restartNamesStreamsAndExtraInfo ||
            Marshal.ReadInt32(input, 8) != filterByFileReference || (ulong)Marshal.ReadInt64(input, 24) != reference)
        {
            return invalidParameter;
        }

        if (LinkQueryError != 0)
        {
            return LinkQueryError;
        }

        if (outputSize < LinkBufferBytesNeeded)
        {
            // ERROR_MORE_DATA can leave an incomplete file entry in the supplied buffer.
            if (ShortBufferError == 234)
            {
                Marshal.WriteInt32(output, 1);
                returned = LayoutHeaderBytes;
            }
            return ShortBufferError;
        }

        var number = (long)(reference & 0xFFFFFFFFFFFF);
        if (!IsInUse(number))
        {
            return handleEndOfFile;
        }

        var answer = LayoutAnswer ?? LayoutOf(number);
        if (answer.Length > outputSize)
        {
            return insufficientBuffer;
        }
        var length = CorruptLinkAnswer?.Invoke(answer) ?? answer.Length;
        Marshal.Copy(answer, 0, output, answer.Length);
        returned = (uint)length;
        return 0;
    }

    // The record's own reference, as it is now, and every name the file's records hold.
    byte[] LayoutOf(long number)
    {
        var sequence = BinaryPrimitives.ReadUInt16LittleEndian(Records.AsSpan(((int)number * RecordSize) + 0x10));
        var reference = (ulong)number | ((ulong)sequence << 48);
        var names = new List<byte>();
        var entries = Enumerable.Range(0, Records.Length / RecordSize)
            .Where(record => IsInUse(record) && (record == number || BaseReferenceOf(record) == reference))
            .SelectMany(FileNamesOf).ToArray();
        for (var index = 0; index < entries.Length; index++)
        {
            var value = entries[index];
            var nameBytes = value[64] * 2;
            var entry = new byte[(LayoutNameHeaderBytes + nameBytes + 7) & ~7];
            BinaryPrimitives.WriteInt32LittleEndian(entry, index == entries.Length - 1 ? 0 : entry.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(4), value[65]);
            value.AsSpan(0, 8).CopyTo(entry.AsSpan(8));
            BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(16), nameBytes);
            value.AsSpan(66, nameBytes).CopyTo(entry.AsSpan(LayoutNameHeaderBytes));
            names.AddRange(entry);
        }

        var header = new byte[LayoutHeaderBytes + LayoutFileBytes];
        BinaryPrimitives.WriteInt32LittleEndian(header, 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), LayoutHeaderBytes);
        var file = header.AsSpan(LayoutHeaderBytes);
        BinaryPrimitives.WriteInt32LittleEndian(file, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(file[16..], reference);
        BinaryPrimitives.WriteInt32LittleEndian(file[24..], entries.Length == 0 ? 0 : LayoutFileBytes);
        BinaryPrimitives.WriteInt32LittleEndian(file[32..], LayoutFileBytes + names.Count);
        var extra = new byte[64];
        BinaryPrimitives.WriteInt64LittleEndian(extra.AsSpan(48), LastUsn);
        return [.. header, .. names, .. extra];
    }

    ulong BaseReferenceOf(int record) =>
        BinaryPrimitives.ReadUInt64LittleEndian(Records.AsSpan((record * RecordSize) + 0x20));

    // The value of each $FILE_NAME a record holds, in record order.
    IEnumerable<byte[]> FileNamesOf(int number)
    {
        const uint fileNameType = 0x30;
        var record = Records.AsSpan(number * RecordSize, RecordSize).ToArray();
        ApplyUpdateSequence(record);
        for (var offset = MftDumpFixture.FirstAttributeOffset(record);
             BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(offset)) is not uint.MaxValue and var type;
             offset += BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(offset + 4)))
        {
            if (type == fileNameType)
            {
                yield return record[(offset + 0x18)..];
            }
        }
    }
}
