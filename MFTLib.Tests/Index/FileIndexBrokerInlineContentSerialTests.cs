using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.Index.InlineContentIndexes;

namespace MFTLib.Tests.Index;

/// <summary>
///     A read through the broker carries the block's full 64-bit serial to the host, whose production read checks it
///     against the opened volume. The <c>FileUtilities.Hooks._getVolumeHandle</c> and <c>Kernel32.Hooks._deviceIoControl</c>
///     seams stand in for the volume, so the check runs unelevated.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexBrokerInlineContentSerialTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void Cleanup()
    {
        FileUtilities.Hooks.ResetToDefaults();
        Kernel32.Hooks.ResetToDefaults();
        NativeTestHooks.NativeResetTestState();
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task Read_WhenTheHostsVolumeSharesOnlyTheLowHalfOfTheBlocksSerial_FailsBeforeAnyAnswer()
    {
        using var image = new TempFile();
        await File.WriteAllBytesAsync(image.Path, new byte[8192], TestContext.CancellationToken);
        NativeTestHooks.NativeSetVolumeRecordSizeOverride(1024);
        var imagePath = image.Path;
        FileUtilities.Hooks._getVolumeHandle = _ => File.OpenHandle(imagePath);
        Kernel32.Hooks._deviceIoControl = (_, code, _, _, output, _, out returned, _) =>
        {
            Assert.AreEqual(0x00090064u, code, "FSCTL_GET_NTFS_VOLUME_DATA");
            Marshal.StructureToPtr(new NtfsVolumeDataBufferNative { VolumeSerialNumber = 0x3333333322222222 }, output, false);
            returned = (uint)Marshal.SizeOf<NtfsVolumeDataBufferNative>();
            return true;
        };
        ulong? hostSerial = null;
        await using var broker = new InProcessBroker(BrokerHostFactory.Create(new()
        {
            ReadInlineContent = (volume, serial, requests, sink, cancellationToken) =>
            {
                hostSerial = serial;
                LiveVolumeAccess.Instance.ReadInlineContent(volume, serial, requests, sink, cancellationToken);
            }
        }));
        var process = broker.Process;
        using var directory = new TempDirectory();
        await using var index = await OpenVolumeAsync(new BrokerInlineContentReader(_ => Task.FromResult(process)),
            0x1111111122222222, directory.Path);
        var answers = 0;

        var result = await index.ReadInlineContentAsync([Entry(index, 7), Entry(index, 6), Entry(index, 10)],
            _ => answers++, CancellationToken.None).WaitAsync(TestContext.CancellationToken);

        Assert.AreEqual(0x1111111122222222UL, hostSerial);
        Assert.AreEqual(RootOperationOutcome.Failed, result.Outcome);
        Assert.AreEqual($"Volume {DriveLetter} does not have the expected serial.", result.Exception!.Message);
        Assert.AreEqual(0, answers);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "valid native layout")]
    [DataRow(false, DisplayName = "volume opened but reader setup fails")]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public async Task ReadFileNames_HoldsTheOpenedVolumeUnlessReaderSetupFails(bool validLayout)
    {
        const uint accessDenied = 5;
        using var volume = new MountedMftFake(MftDumpFixture.Standard()) { VolumeDataError = validLayout ? 0 : accessDenied };
        var volumeHandle = FakeVolumeHandle.Create();
        FileUtilities.Hooks._getVolumeHandle = _ => volumeHandle;

        await using var harness = new ScriptedWatchBrokerHarness(TestContext.CancellationToken, tip: new(7, 110),
            seams: new ScriptedBrokerSeams
            {
                OpenFileNameLookup = LiveVolumeAccess.Instance.OpenFileNameLookup
            });
        var source = new BrokerMftBlockProducer(harness.ConnectAsync).CreateIndexSource().WatchSource!;
        var token = harness.CancellationToken;
        await using var watch = await source.StartAsync(new IndexWatchTarget('C', new UsnJournalCursor(7, 100)), token);
        await using var reader = watch.ReadAsync(token).GetAsyncEnumerator(token);
        var run = await harness.Watch('C').RunAsync(1);
        var timestamp = new DateTime(2026, 11, 18, 6, 0, 0, DateTimeKind.Utc);
        run.Push([
            new UsnJournalEntry(new UsnJournalEntryOptions
            {
                RecordNumber = 7,
                ParentRecordNumber = 5,
                SequenceNumber = 1,
                Usn = 101,
                TimestampUtc = timestamp,
                Reason = UsnReason.HardLinkChange,
                FileAttributes = FileAttributes.Archive,
                FileName = "stale-name.txt"
            }),
            new UsnJournalEntry(new UsnJournalEntryOptions
            {
                RecordNumber = 9,
                ParentRecordNumber = 5,
                SequenceNumber = 1,
                Usn = 102,
                TimestampUtc = timestamp,
                Reason = UsnReason.HardLinkChange,
                FileAttributes = FileAttributes.Archive,
                FileName = "stale-leaf.txt"
            })
        ], nextUsn: 110);

        var batch = await WatchReads.NextBatchAsync(reader, token);

        if (!validLayout)
        {
            Assert.IsTrue(volumeHandle.IsClosed, "A failed reader open releases the lookup volume before writing the batch.");
        }
        FileNameResolution[] expected = validLayout
            ? [new FileNameResolution(7, 1, FileNameLookupOutcome.Resolved, 6, "Notes.txt"),
                new FileNameResolution(9, 1, FileNameLookupOutcome.Resolved, 8, "leaf.txt")]
            : [FileNameResolution.Unreadable(7, 1), FileNameResolution.Unreadable(9, 1)];
        CollectionAssert.AreEqual(expected, batch.FileNames.ToArray());
        Assert.IsInstanceOfType<VolumeCatchUpProgress>(await WatchReads.NextAsync(reader, token));
        Assert.IsInstanceOfType<VolumeCaughtUp>(await WatchReads.NextAsync(reader, token));
        Assert.AreEqual(!validLayout, volumeHandle.IsClosed, "The watch holds a lookup volume that works.");
    }
}
