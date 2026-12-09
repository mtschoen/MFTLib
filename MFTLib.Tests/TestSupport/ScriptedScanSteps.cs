using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;

namespace MFTLib.Tests.TestSupport;

/// <summary>Host-side steps of a scan that a test scripts on a <see cref="ScriptedBroker" />.</summary>
static class ScriptedScanSteps
{
    extension(ScriptedBroker broker)
    {
        /// <summary>Answers a scan's volume query, accepts its volume channel, and reads its ArmAndScan order.</summary>
        public async Task<(Stream Pipe, BrokerFrame Order)> AcceptScanAsync(NtfsVolumeInformation volume)
        {
            await broker.AnswerQueryVolumeAsync(volume);
            var pipe = await broker.AcceptChannelAsync();
            var order = await HostChannelHarness.ReadFrameAsync(pipe, broker.CancellationToken)
                        ?? throw new InvalidOperationException("The scan channel closed before its ArmAndScan order.");
            return (pipe, order);
        }

        /// <summary>Writes a two-record block into a section the client created, as the host's section writer would.</summary>
        public void WriteSection(string sectionName, UsnJournalCursor cursor)
        {
            using var writer = new RecordingBlockSectionWriter(new FakeTimeProvider(), broker.Sections.Resolve);
            using var source = RowWriting.Source(
            [
                [new MftRecord(5, 5, new MftRecordFields(3), ".")],
                [new MftRecord(20, 5, new MftRecordFields(1), "file.txt")]
            ]);
            writer.Write(new BlockSectionTarget(sectionName, DeleteOnClose: false), cursor, source,
                new MftScanOptions(), default, CancellationToken.None);
        }
    }
}
