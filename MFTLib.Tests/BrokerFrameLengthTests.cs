using System.Buffers;
using System.Buffers.Binary;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// A length prefix no frame can have is malformed data on either side: it is rejected before
// anything is allocated for it, instead of overflowing the frame size or exhausting memory.
[TestClass]
public class BrokerFrameLengthTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FrameIo_ObservesCallerCancellation(bool write)
    {
        var pair = new InMemoryPipePair();
        var writes = new HeldWrites();
        await using var client = writes.Wrap(pair.Client);
        await using var host = pair.Host;
        using var cancellation = new CancellationTokenSource();
        var pending = write
            ? HostChannelHarness.WriteFrameAsync(cancellationToken: cancellation.Token, stream: client, frame: BrokerFrame.QueryVolume(1, 'C'))
            : HostChannelHarness.ReadFrameAsync(cancellationToken: cancellation.Token, stream: client);

        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => pending).WaitAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public void ArmAndScan_FrameLengthIsKindSectionFlagsAndSerial()
    {
        const string sectionName = "section-C";
        var buffer = new ArrayBufferWriter<byte>();

        BrokerProtocol.Write(buffer, BrokerFrame.ArmAndScan(sectionName, includeFreed: true, deleteOnClose: false, expectedVolumeSerial: 0));

        var expectedLength = 1 + 4 + (2 * sectionName.Length) + 1 + 1 + 8;
        Assert.AreEqual(expectedLength, BinaryPrimitives.ReadInt32LittleEndian(buffer.WrittenSpan));
        Assert.AreEqual(expectedLength + 4, buffer.WrittenCount);
    }

    [TestMethod]
    [DataRow(int.MaxValue)]
    [DataRow(BrokerFrameStream.MaximumFrameLength + 1)]
    public async Task Host_ControlFrameLengthBeyondMaximum_EndsSessionWithInvalidData(int length)
    {
        var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: BrokerHostFactory.Create(new() { ScanVolume = (_, _, _, _, _, _) => [], ProcessorCount = null }));
        try
        {
            await harness.SendRawControlAsync(writer => WriteLengthPrefix(writer, length));

            var exception = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => harness.Serve.WaitAsync(TestContext.CancellationToken));
            Assert.Contains(length.ToString(System.Globalization.CultureInfo.InvariantCulture), exception.Message);
        }
        finally
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await harness.DisposeAsync());
        }
    }

    [TestMethod]
    public async Task Host_VolumeFirstRequestLengthBeyondMaximum_WritesErrorAndOtherRequestsContinue()
    {
        await using var harness = new HostChannelHarness(cancellationToken: TestContext.CancellationToken, host: BrokerHostFactory.Create(new() { ScanVolume = (_, _, _, _, _, _) => [], ProcessorCount = null }));
        var pipe = await harness.OpenChannelAsync('C');

        await HostChannelHarness.WriteRawAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, write: writer => WriteLengthPrefix(writer, int.MaxValue));
        var frames = await HostChannelHarness.ReadToEndAsync(cancellationToken: TestContext.CancellationToken, stream: pipe);

        Assert.HasCount(1, frames);
        Assert.AreEqual(BrokerFrameKind.Error, frames[0].Kind);
        Assert.Contains("malformed", frames[0].Message!);
        await harness.SendControlAsync(BrokerFrame.QueryVolume(8, 'C'));
        Assert.AreEqual(BrokerFrameKind.VolumeInfo, (await harness.ReadControlAsync()).Kind,
            "Only the channel that received the malformed frame ends.");
    }

    [TestMethod]
    public async Task Client_ControlFrameLengthBeyondMaximum_EndsProcessWithChannelLost()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var ended = broker.Process.Ended;
        var pending = broker.Process.QueryVolumeAsync('C', CancellationToken.None);
        await broker.ReadRequestAsync();

        await broker.WriteRawControlAsync(writer => WriteLengthPrefix(writer, int.MaxValue));

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => pending.WaitAsync(TestContext.CancellationToken));
        Assert.IsNull(lost.Volume);
        Assert.Contains("2147483647", await ended.WaitAsync(TestContext.CancellationToken));
    }

    [TestMethod]
    public async Task Client_VolumeFrameLengthBeyondMaximum_ScanFailsWithChannelLost()
    {
        await using var broker = new ScriptedBroker(cancellationToken: TestContext.CancellationToken);
        var scan = broker.Process.ScanVolumeAsync(TestBlockSections.Target(), new MftScanOptions(),
            null, CancellationToken.None);
        await broker.AnswerQueryVolumeAsync(new NtfsVolumeInformation(1024 * 1000, 1024));
        await using var pipe = await broker.AcceptChannelAsync();
        Assert.AreEqual(BrokerFrameKind.ArmAndScan, (await HostChannelHarness.ReadFrameAsync(pipe, TestContext.CancellationToken))?.Kind);

        await HostChannelHarness.WriteRawAsync(cancellationToken: TestContext.CancellationToken, stream: pipe, write: writer => WriteLengthPrefix(writer, int.MaxValue));

        var lost = await Assert.ThrowsExactlyAsync<BrokerChannelLostException>(() => scan.WaitAsync(TestContext.CancellationToken));
        Assert.AreEqual('C', lost.Volume);
        Assert.IsInstanceOfType<InvalidDataException>(lost.InnerException);
    }

    static void WriteLengthPrefix(IBufferWriter<byte> writer, int length)
    {
        BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), length);
        writer.Advance(4);
    }

    public TestContext TestContext { get; set; } = null!;
}
