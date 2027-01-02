using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>Host-side steps of a scan that a test scripts on a <see cref="ScriptedBroker" />.</summary>
static class ScriptedScanSteps
{
    extension(ScriptedBroker broker)
    {
        /// <summary>Answers a scan's volume query, accepts its volume channel, and reads its ArmAndScan order.</summary>
        public async Task<(Stream Pipe, ArmAndScanFrame Order)> AcceptScanAsync(NtfsVolumeInformation volume)
        {
            await broker.AnswerQueryVolumeAsync(volume);
            var pipe = await broker.AcceptChannelAsync();
            var order = await HostChannelHarness.ReadFrameAsync<ArmAndScanFrame>(pipe, broker.CancellationToken);
            return (pipe, order);
        }

        /// <summary>Writes a two-record block into a section the client created, as the host's section writer would.</summary>
        public void WriteSection(string sectionName, UsnJournalCursor cursor)
        {
            var block = broker.Sections.Resolve(sectionName)!;
            var writer = new BlockWriter(block);
            using var source = RowWriting.Source(
            [
                [new MftRecord(5, 5, new MftRecordFields(3), ".")],
                [new MftRecord(20, 5, new MftRecordFields(1), "file.txt")]
            ]);
            MftBlockRowWriter.WriteRows(writer, source, new MftScanOptions(), null, rows =>
            {
                rows.Links.Finalize(MftBlockLinkSink.Instance);
                writer.SetJournalCursor(cursor);
                return rows.BaseWrite;
            }, CancellationToken.None);
        }
    }
}
