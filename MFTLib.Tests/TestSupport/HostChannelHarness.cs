using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Runs <see cref="JournalBrokerHost.ServeAsync" /> over an in-memory control pipe and
///     in-memory volume pipes, and speaks raw frames to it the way a client would. Volume pipes
///     are created on demand by name, so the default connector hands the host the host end and a
///     test reads the client end of the same name. Reads skip <see cref="BrokerFrameKind.Heartbeat" />
///     frames, as the client does, unless a test asks for them.
/// </summary>
sealed class HostChannelHarness : IAsyncDisposable
{
    readonly ConcurrentDictionary<string, InMemoryPipePair> _pipes = new(StringComparer.Ordinal);
    readonly InMemoryPipePair _control = new();
    readonly CancellationToken _cancellationToken;
    readonly Func<string, Stream, Stream>? _wrapVolumePipe;
    readonly Task? _connectionsReleased;
    uint _nextRequestId;
    int _nextPipe;

    /// <summary>Starts <see cref="JournalBrokerHost.ServeAsync" /> on <paramref name="host" /> over a fresh control pipe.</summary>
    /// <param name="cancellationToken">The test's cooperative timeout token, observed by every frame read and write.</param>
    /// <param name="host">The host under test.</param>
    /// <param name="blockSectionWriter">The session's section writer; null serves a watch-only session.</param>
    /// <param name="connectChannel">The volume-pipe connector; null connects the named in-memory pipe.</param>
    /// <param name="breakableControl">
    ///     Serve the control pipe through a <see cref="BrokenPipeStream" />, exposed as
    ///     <see cref="BreakableControl" />, so a test can make the host's control writes fail.
    /// </param>
    /// <param name="wrapVolumePipe">Wraps the host end the default connector hands the host, given the pipe's name.</param>
    /// <param name="connectionsReleased">
    ///     Holds every connection the default connector makes until it completes, so a test can
    ///     let the host start waiting for a connection before the connection exists.
    /// </param>
    public HostChannelHarness(JournalBrokerHost host, IBlockSectionWriter? blockSectionWriter = null,
        BrokerChannelConnector? connectChannel = null, bool breakableControl = false,
        Func<string, Stream, Stream>? wrapVolumePipe = null, Task? connectionsReleased = null,
        CancellationToken cancellationToken = default)
    {
        _cancellationToken = cancellationToken;
        _wrapVolumePipe = wrapVolumePipe;
        _connectionsReleased = connectionsReleased;
        BreakableControl = breakableControl ? new BrokenPipeStream(_control.Host) : null;
        Serve = host.ServeAsync(BreakableControl ?? _control.Host, connectChannel ?? ConnectInMemoryAsync,
            blockSectionWriter, CancellationToken.None);
    }

    public BrokenPipeStream? BreakableControl { get; }

    /// <summary>The host's session; completes when <see cref="JournalBrokerHost.ServeAsync" /> returns.</summary>
    public Task Serve { get; }

    public uint NextRequestId() => Interlocked.Increment(ref _nextRequestId);

    public static string PipePrefix(VolumeKey volume) =>
        $"{BrokerFrame.PipeNamePrefix}{(byte)volume.Validated().Letter:x2}";

    public string NextPipeName(char drive) =>
        $"{PipePrefix(drive)}{Interlocked.Increment(ref _nextPipe):x6}";

    /// <summary>The connector the host uses by default: the host end of the named in-memory pipe.</summary>
    public async Task<Stream> ConnectInMemoryAsync(string pipeName, CancellationToken cancellationToken)
    {
        if (_connectionsReleased != null)
        {
            await _connectionsReleased.WaitAsync(cancellationToken);
        }

        var hostEnd = Pipe(pipeName).Host;
        return _wrapVolumePipe?.Invoke(pipeName, hostEnd) ?? hostEnd;
    }

    /// <summary>The client end of the named in-memory volume pipe.</summary>
    public Stream VolumePipe(string pipeName) => Pipe(pipeName).Client;

    InMemoryPipePair Pipe(string pipeName) => _pipes.GetOrAdd(pipeName, _ => new InMemoryPipePair());

    public Task SendControlAsync(BrokerFrame frame) => WriteFrameAsync(_control.Client, frame, _cancellationToken);

    public Task SendRawControlAsync(Action<IBufferWriter<byte>> write) => WriteRawAsync(_control.Client, write, _cancellationToken);

    public async Task<BrokerFrame> ReadControlAsync(bool includeHeartbeats = false)
    {
        return await ReadFrameAsync(_control.Client, includeHeartbeats, _cancellationToken) ??
               throw new AssertFailedException("The control pipe ended.");
    }

    public async Task<TFrame> ReadControlAsync<TFrame>(bool includeHeartbeats = false)
        where TFrame : BrokerFrame
    {
        var frame = await ReadControlAsync(includeHeartbeats);
        if (frame is TFrame typed)
        {
            return typed;
        }

        var detail = frame is ErrorFrame error ? $": {error.Message}" : string.Empty;
        throw new AssertFailedException($"Expected {typeof(TFrame).Name} on control pipe, got {frame.Kind}{detail}.");
    }

    /// <summary>Opens a volume channel and returns the client end of its pipe once ChannelOpened arrives.</summary>
    public async Task<Stream> OpenChannelAsync(VolumeKey volume)
    {
        var requestId = NextRequestId();
        var pipeName = NextPipeName(volume.Letter);
        await SendControlAsync(new OpenChannelFrame(requestId, volume, pipeName));
        var reply = await ReadControlAsync<ChannelOpenedFrame>();
        Assert.AreEqual(requestId, reply.RequestId);
        return VolumePipe(pipeName);
    }

    public async Task<Stream> OpenScanChannelAsync(VolumeKey volume, string? sectionName = null,
        ulong expectedVolumeSerial = 0)
    {
        var targetSectionName = sectionName ?? NamedBlockSection.BuildSectionName(volume);
        var pipe = await OpenChannelAsync(volume);
        await WriteFrameAsync(pipe,
            new ArmAndScanFrame(targetSectionName, IncludeFreed: false, DeleteOnClose: false,
                expectedVolumeSerial), _cancellationToken);
        return pipe;
    }

    public async Task<Stream> OpenWatchChannelAsync(VolumeKey volume, UsnJournalCursor since)
    {
        var pipe = await OpenChannelAsync(volume);
        await WriteFrameAsync(pipe, new StartWatchFrame(since), _cancellationToken);
        return pipe;
    }

    public async Task<Stream> OpenInlineContentChannelAsync(VolumeKey volume, MftRecordReadRequest[] requests)
    {
        var pipe = await OpenChannelAsync(volume);
        await WriteFrameAsync(pipe,
            new ReadInlineContentFrame(requests, 0xA1B2C3D4), _cancellationToken);
        return pipe;
    }

    /// <summary>The client closing its end of the control pipe.</summary>
    public ValueTask CloseControlAsync() => _control.Client.DisposeAsync();

    public static Task WriteFrameAsync(Stream stream, BrokerFrame frame, CancellationToken cancellationToken) =>
        WriteRawAsync(stream, writer => BrokerProtocol.Write(writer, frame), cancellationToken);

    /// <summary>Writes bytes no frame encodes: a bad length prefix, a truncated frame, a malformed payload.</summary>
    public static async Task WriteRawAsync(Stream stream, Action<IBufferWriter<byte>> write, CancellationToken cancellationToken)
    {
        var buffer = new ArrayBufferWriter<byte>();
        write(buffer);
        await stream.WriteAsync(buffer.WrittenMemory, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>The next frame, or null once the host has closed its end.</summary>
    public static Task<BrokerFrame?> ReadFrameAsync(Stream stream, CancellationToken cancellationToken) =>
        ReadFrameAsync(stream, includeHeartbeats: false, cancellationToken);

    /// <summary>The next frame, or null once the host has closed its end.</summary>
    public static Task<TFrame> ReadFrameAsync<TFrame>(Stream stream, CancellationToken cancellationToken)
        where TFrame : BrokerFrame =>
        ReadFrameAsync<TFrame>(stream, includeHeartbeats: false, cancellationToken);

    /// <summary>The next frame, asserting its concrete type.</summary>
    public static async Task<TFrame> ReadFrameAsync<TFrame>(Stream stream, bool includeHeartbeats, CancellationToken cancellationToken)
        where TFrame : BrokerFrame
    {
        var frame = await ReadFrameAsync(stream, includeHeartbeats, cancellationToken)
                    ?? throw new AssertFailedException($"Expected {typeof(TFrame).Name}, but the pipe ended.");
        if (frame is TFrame typed)
        {
            return typed;
        }

        var detail = frame is ErrorFrame error ? $": {error.Message}" : string.Empty;
        throw new AssertFailedException($"Expected {typeof(TFrame).Name}, got {frame.Kind}{detail}.");
    }

    /// <summary>The next frame, or null once the host has closed its end.</summary>
    public static async Task<BrokerFrame?> ReadFrameAsync(Stream stream, bool includeHeartbeats, CancellationToken cancellationToken)
    {
        while (true)
        {
            var frame = await ReadAnyFrameAsync(stream, cancellationToken);
            if (includeHeartbeats || frame is not HeartbeatFrame)
            {
                return frame;
            }
        }
    }

    static async Task<BrokerFrame?> ReadAnyFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, cancellationToken);
        if (read == 0)
        {
            return null;
        }

        Assert.AreEqual(header.Length, read, "The pipe ended inside a frame header.");
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        var frame = new byte[4 + length];
        header.CopyTo(frame, 0);
        await stream.ReadExactlyAsync(frame.AsMemory(4), cancellationToken);
        return BrokerProtocol.ReadFrame(frame, out _);
    }

    /// <summary>Every frame until the host closes its end.</summary>
    public static Task<List<BrokerFrame>> ReadToEndAsync(Stream stream, CancellationToken cancellationToken) =>
        ReadToEndAsync(stream, includeHeartbeats: false, cancellationToken);

    /// <summary>Every frame until the host closes its end.</summary>
    public static async Task<List<BrokerFrame>> ReadToEndAsync(Stream stream, bool includeHeartbeats, CancellationToken cancellationToken)
    {
        var frames = new List<BrokerFrame>();
        while (await ReadFrameAsync(stream, includeHeartbeats, cancellationToken) is { } frame)
        {
            frames.Add(frame);
        }

        return frames;
    }

    public async ValueTask DisposeAsync()
    {
        await CloseControlAsync();
        try
        {
            await Serve;
        }
        finally
        {
            if (BreakableControl != null)
            {
                await BreakableControl.DisposeAsync();
            }

            await _control.DisposeAsync();
            foreach (var pipe in _pipes.Values)
            {
                await pipe.DisposeAsync();
            }
        }
    }
}
