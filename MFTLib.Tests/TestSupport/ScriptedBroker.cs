using System.Buffers;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A <see cref="BrokerProcess" /> whose host side is the test itself: the test reads each
///     control request and writes whatever frames it wants on the control pipe and on each volume
///     pipe, including orders and replies a real host never produces.
/// </summary>
sealed class ScriptedBroker : IAsyncDisposable
{
    readonly Stream _hostControl;

    public ScriptedBroker(TimeProvider? clock = null, Func<Stream, Stream>? wrapClientControl = null,
        Func<string, Stream, Stream>? wrapClientVolumePipe = null,
        Func<IBrokerPipeFactory, IBrokerPipeFactory>? wrapPipeFactory = null, CancellationToken cancellationToken = default)
    {
        CancellationToken = cancellationToken;
        var (client, host) = new InMemoryPipePair();
        _hostControl = host;
        Pipes = new InMemoryBrokerPipes(new BrokerTestHarnessOptions { TimeProvider = new FakeTimeProvider() }, wrapClientVolumePipe);
        var processPipes = wrapPipeFactory?.Invoke(Pipes) ?? Pipes;
        Process = new BrokerProcess(wrapClientControl?.Invoke(client) ?? client, processPipes, Sections.Create,
            clock ?? new FakeTimeProvider());
    }

    public BrokerProcess Process { get; }

    public InMemoryBrokerPipes Pipes { get; }

    public TestBlockSections Sections { get; } = new();

    public CancellationToken CancellationToken { get; }

    public async Task<BrokerFrame> ReadRequestAsync()
    {
        return await HostChannelHarness.ReadFrameAsync(_hostControl, CancellationToken)
               ?? throw new AssertFailedException("The client closed its control pipe.");
    }

    public async Task<TFrame> ReadRequestAsync<TFrame>()
        where TFrame : BrokerFrame
    {
        var frame = await ReadRequestAsync();
        if (frame is TFrame typed)
        {
            return typed;
        }

        var detail = frame is ErrorFrame error ? $": {error.Message}" : string.Empty;
        throw new AssertFailedException($"Expected {typeof(TFrame).Name} request, got {frame.Kind}{detail}.");
    }

    public Task WriteControlAsync(BrokerFrame frame) =>
        HostChannelHarness.WriteFrameAsync(_hostControl, frame, CancellationToken);

    public Task WriteRawControlAsync(Action<IBufferWriter<byte>> write) =>
        HostChannelHarness.WriteRawAsync(_hostControl, write, CancellationToken);

    /// <summary>Reads the next request, which must be a volume query, and answers it.</summary>
    public async Task AnswerQueryVolumeAsync(NtfsVolumeInformation volume)
    {
        var request = await ReadRequestAsync<QueryVolumeFrame>();
        await WriteControlAsync(new VolumeInfoFrame(request.RequestId,
            volume.BytesPerFileRecordSegment, volume.MftValidDataLength));
    }

    /// <summary>Reads the next request, which must open a channel, connects it, and acknowledges it.</summary>
    public async Task<Stream> AcceptChannelAsync()
    {
        var request = await ReadRequestAsync<OpenChannelFrame>();
        var pipe = await Pipes.ConnectAsync(request.RequirePipeName(), CancellationToken);
        await WriteControlAsync(new ChannelOpenedFrame(request.RequestId));
        return pipe;
    }

    /// <summary>The host closing its end of the control pipe, as a broker process that exits does.</summary>
    public ValueTask CloseControlAsync() => _hostControl.DisposeAsync();

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Process.DisposeAsync().AsTask();
        }
        finally
        {
            await _hostControl.DisposeAsync().AsTask();
            Sections.Dispose();
        }
    }
}

sealed class ConnectedPipeGate(IBrokerPipeFactory inner, TestGate gate) : IBrokerPipeFactory
{
    public BrokerPipeListener Listen(string pipeName)
    {
        var listener = inner.Listen(pipeName);
        return new BrokerPipeListener(listener.PipeName, async cancellationToken =>
        {
            var stream = await listener.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            gate.MarkEntered();
            // The actual connection already completed. Delay delivery, not the physical connection;
            // disposal cancelling the original connect token must not discard this acquired stream.
            await gate.WaitForReleaseAsync(CancellationToken.None).ConfigureAwait(false);
            return stream;
        }, listener.DisposeAsync);
    }
}
