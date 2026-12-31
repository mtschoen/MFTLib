using System.Buffers.Binary;

namespace MFTLib.Tests.TestSupport;

/// <summary>Answers file layout requests from a synthetic dump.</summary>
sealed partial class MountedMftFake : IDisposable
{
    internal const int RecordSize = 1024;
    const uint InvalidFunction = 1;

    // The native side holds only a function pointer, so this instance keeps the delegate alive while it is armed.
    readonly NativeTestHooks.FileRecordControlSource _source;

    internal MountedMftFake(byte[] dump)
    {
        Records = dump;
        _source = Answer;
        NativeTestHooks.NativeSetFileRecordControlSource(_source);
    }

    byte[] Records { get; }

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
            QueryFileLayout => AnswerFileLayout(input, output, outputSize, out returned),
            _ => InvalidFunction
        };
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
