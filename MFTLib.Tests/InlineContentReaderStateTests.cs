using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The native inline-content reader where only process-global native state reaches: a volume image through the
///     record-size override, an injected read failure, an injected cancellation, and a counted native call. Isolated
///     like every class that touches the native hooks.
/// </summary>
[TestClass]
[DoNotParallelize]
[TestCategory("DumpFile")]
public sealed partial class InlineContentReaderStateTests : IDisposable
{
    readonly TempDirectory _directory = new("mftlib-inline-state");
    readonly CancellationTokenSource _cancellation = new();

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        MFTLibNative.Hooks.ResetToDefaults();
        _cancellation.Dispose();
        _directory.Dispose();
    }

    string WriteDump(int recordSize, int recordCount, Dictionary<int, DumpRecord> records) =>
        MftDumpFixture.WriteFile(_directory.Path, MftDumpFixture.Build(recordSize, recordCount, records));

    static Dictionary<int, DumpRecord> Files(int recordCount, int contentLength, int recordSize = 1024)
    {
        var records = new Dictionary<int, DumpRecord>
        {
            [0] = new DumpRecord("$MFT", 5),
            [5] = new DumpRecord(".", 5) { IsDirectory = true }
        };
        for (var number = 16; number < recordCount; number++)
        {
            records[number] = new DumpRecord("f.bin", 5)
            {
                Content = InlineContentDump.Pattern(number, Math.Min(contentLength, InlineContentDump.LargestContent(recordSize, "f.bin")))
            };
        }

        return records;
    }

    static MftRecordReadRequest[] Everything(int first, int recordCount) =>
        Enumerable.Range(first, recordCount - first)
            .Select(number => new MftRecordReadRequest(number, 1)).ToArray();
}
