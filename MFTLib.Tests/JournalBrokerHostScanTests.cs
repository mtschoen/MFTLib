using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// Catch-up cases install process-global journal overrides, so this class runs nonparallel.
[TestClass]
[DoNotParallelize]
public partial class JournalBrokerHostScanTests
{
    static readonly UsnJournalCursor Armed = new(7, 1000);
    static readonly UsnJournalCursor ScanArmedCursor = new(7UL, 100L);
    static readonly UsnJournalCursor ArmedCursor = new(71, 12345);
    static readonly NtfsVolumeInformation ControlVolume = new(1024 * 1000, 1024);

    public TestContext TestContext { get; set; } = null!;

    static MftRecord ScanRecord(ulong recordNumber, string name, ushort flags = 1) =>
        new(recordNumber, 5, new MftRecordFields(flags, FileAttributes.Archive, 100, RowWriting.KnownFileTime), name);

    async Task<List<BrokerFrame>> ScanFramesAsync(HostChannelHarness harness, char drive = 'C',
        string? sectionName = null)
    {
        var pipe = await harness.OpenScanChannelAsync(drive, sectionName);
        return await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);
    }

    async Task<List<BrokerFrame>> ScanAsync(JournalBrokerHost host, IBlockSectionWriter? blockSectionWriter)
    {
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: host, blockSectionWriter: blockSectionWriter);
        return await ScanFramesAsync(harness);
    }
}
