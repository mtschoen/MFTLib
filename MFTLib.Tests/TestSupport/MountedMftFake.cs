using System.Buffers.Binary;
using System.Runtime.InteropServices;
using MFTLib.NativeInterop;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Answers the control codes a file record reader issues, from the records of a synthetic dump, as a mounted
///     NTFS volume does: a record that is not in use is answered with the nearest lower one that is, every record
///     arrives with its update sequence array already applied, and a file's links are the names its records hold. A class that uses it is nonparallel and calls
///     <see cref="NativeTestHooks.NativeResetTestState" /> in its cleanup.
/// </summary>
sealed partial class MountedMftFake : IDisposable
{
    internal const int RecordSize = 1024;
    const uint GetNtfsVolumeData = 0x00090064;
    const uint GetNtfsFileRecord = 0x00090068;
    const uint InvalidFunction = 1;
    const int OutputHeaderBytes = 12;

    // The native side holds only a function pointer, so this instance keeps the delegate alive while it is armed.
    readonly NativeTestHooks.FileRecordControlSource _source;

    internal MountedMftFake(byte[] dump)
    {
        Records = dump;
        _source = Answer;
        NativeTestHooks.NativeSetFileRecordControlSource(_source);
    }

    /// <summary>The dump the next answers come from; a test replaces it to change the volume between batches.</summary>
    internal byte[] Records { get; set; }

    /// <summary>Every record number asked for, in call order.</summary>
    internal List<long> Queried { get; } = [];

    /// <summary>The error the volume data query fails with; zero answers it.</summary>
    internal uint VolumeDataError { get; init; }

    /// <summary>The record size the volume data reports.</summary>
    internal uint ReportedRecordSize { get; init; } = RecordSize;

    /// <summary>Record numbers whose query fails with <c>ERROR_FILE_CORRUPT</c>.</summary>
    internal IReadOnlySet<long> CorruptRecords { get; init; } = new HashSet<long>();

    /// <summary>The length every answer declares for its record.</summary>
    internal uint AnsweredRecordLength { get; init; } = RecordSize;

    public void Dispose()
    {
        NativeTestHooks.NativeSetFileRecordControlSource(null);
        GC.KeepAlive(_source);
    }

    // The one dispatcher for every control code. An exception cannot cross the native frame, so an unexpected code
    // fails the call and the test sees the error.
    uint Answer(uint controlCode, IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned)
    {
        returned = 0;
        return controlCode switch
        {
            GetNtfsVolumeData => AnswerVolumeData(output, out returned),
            GetNtfsFileRecord => AnswerFileRecord(Marshal.ReadInt64(input), output, outputSize, out returned),
            QueryFileLayout => AnswerFileLayout(input, output, outputSize, out returned),
            _ => InvalidFunction
        };
    }

    uint AnswerVolumeData(IntPtr output, out uint returned)
    {
        returned = 0;
        if (VolumeDataError != 0)
        {
            return VolumeDataError;
        }

        Marshal.StructureToPtr(new NtfsVolumeDataBufferNative
        {
            MftValidDataLength = Records.Length,
            BytesPerFileRecordSegment = ReportedRecordSize
        }, output, false);
        returned = (uint)Marshal.SizeOf<NtfsVolumeDataBufferNative>();
        return 0;
    }

    uint AnswerFileRecord(long requested, IntPtr output, uint outputSize, out uint returned)
    {
        const uint fileCorrupt = 1392;
        const uint insufficientBuffer = 122;
        returned = 0;
        Queried.Add(requested);
        if (CorruptRecords.Contains(requested))
        {
            return fileCorrupt;
        }

        if (outputSize < OutputHeaderBytes + RecordSize)
        {
            return insufficientBuffer;
        }

        var number = requested;
        while (!IsInUse(number))
        {
            number--;
        }

        var record = Records.AsSpan((int)number * RecordSize, RecordSize).ToArray();
        ApplyUpdateSequence(record);
        var sequence = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x10));
        Marshal.WriteInt64(output, number | ((long)sequence << 48));
        Marshal.WriteInt32(output, 8, (int)AnsweredRecordLength);
        Marshal.Copy(record, 0, output + OutputHeaderBytes, RecordSize);
        returned = OutputHeaderBytes + RecordSize;
        return 0;
    }

    bool IsInUse(long number) =>
        (BinaryPrimitives.ReadUInt16LittleEndian(Records.AsSpan(((int)number * RecordSize) + 0x16)) & 1) != 0;

    static void ApplyUpdateSequence(Span<byte> record)
    {
        var array = record[MftDumpFixture.UpdateSequenceArrayOffset..];
        for (var sector = 1; sector <= RecordSize / 512; sector++)
        {
            array.Slice(sector * 2, 2).CopyTo(record[((sector * 512) - 2)..]);
        }
    }
}
