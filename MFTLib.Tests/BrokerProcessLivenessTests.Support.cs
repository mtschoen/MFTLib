using System.Buffers;
using System.Collections.Concurrent;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public partial class BrokerProcessLivenessTests
{
    static int FrameLength(BrokerFrame frame)
    {
        var buffer = new ArrayBufferWriter<byte>();
        BrokerProtocol.Write(buffer, frame);
        return buffer.WrittenCount;
    }

    // A ScriptedBroker on a fake clock whose control pipe and volume pipes count what the client has read.
    sealed class LivenessSession : IAsyncDisposable
    {
        readonly ConcurrentDictionary<string, ReadCounter> _driveReads = new(StringComparer.Ordinal);
        long _controlSent;

        public LivenessSession(TimeProvider clock, CancellationToken cancellationToken)
        {
            Broker = new ScriptedBroker(clock, ControlReads.Wrap,
                (pipeName, stream) => VolumeReads(pipeName).Wrap(stream), cancellationToken: cancellationToken);
        }

        public ScriptedBroker Broker { get; }

        public BrokerProcess Process => Broker.Process;

        public ReadCounter ControlReads { get; } = new();

        ReadCounter VolumeReads(string pipeName) => _driveReads.GetOrAdd(pipeName, _ => new ReadCounter());

        public Task SendControlAsync(BrokerFrame frame)
        {
            _controlSent += FrameLength(frame);
            return Broker.WriteControlAsync(frame);
        }

        // Completes once the client has read every control byte sent and waits for more.
        public Task ControlSettledAsync() => ControlReads.WhenReadPendingAfter(_controlSent);

        public async Task AnswerQueryVolumeAsync(NtfsVolumeInformation volume)
        {
            var request = await Broker.ReadRequestAsync<QueryVolumeFrame>();
            await SendControlAsync(new VolumeInfoFrame(request.RequestId, volume.BytesPerFileRecordSegment, volume.MftValidDataLength));

        }

        // Starts a scan and scripts it to the point where the client waits for ScanReady.
        public async Task<StubbedScan> StartScanAsync(char letter, IProgress<BlockWriteProgress>? progress = null)
        {
            var scan = Broker.Process.ScanVolumeAsync(TestBlockSections.Target() with { Volume = letter },
                new MftScanOptions(), progress, CancellationToken.None);
            await AnswerQueryVolumeAsync(Volume);
            var open = await Broker.ReadRequestAsync<OpenChannelFrame>();
            var pipeName = open.RequirePipeName();
            var pipe = await Broker.Pipes.ConnectAsync(pipeName, CancellationToken.None);
            await SendControlAsync(new ChannelOpenedFrame(open.RequestId));
            Assert.AreEqual(BrokerFrameKind.ArmAndScan, (await HostChannelHarness.ReadFrameAsync(pipe, Broker.CancellationToken))?.Kind);
            var scripted = new StubbedScan(pipe, VolumeReads(pipeName), scan, Broker.CancellationToken);
            await scripted.SendAsync(new CursorFrame(new UsnJournalCursor(7, 1000)));
            await scripted.SettledAsync();
            return scripted;
        }

        public ValueTask DisposeAsync() => Broker.DisposeAsync();
    }

    // The host's end of one scan channel, with the count of bytes it has sent.
    sealed class StubbedScan(Stream hostPipe, ReadCounter reads, Task<BrokerScanResult> scan, CancellationToken cancellationToken)
    {
        long _sent;

        public Stream HostPipe => hostPipe;

        public Task<BrokerScanResult> Scan => scan;

        public Task SendAsync(BrokerFrame frame)
        {
            _sent += FrameLength(frame);
            return HostChannelHarness.WriteFrameAsync(hostPipe, frame, cancellationToken);
        }

        public Task SettledAsync() => reads.WhenReadPendingAfter(_sent);

        // The rest of a scan: ScanReady, the terminal ScanCompleted, then the host closing the channel.
        public async Task FinishAsync()
        {
            await SendAsync(new LinkCapacityFrame(0));
            await SendAsync(new ScanReadyFrame(0));
            await SendAsync(new ScanCompletedFrame());
            await hostPipe.DisposeAsync().AsTask();
        }
    }

    // Delivers bytes only after its gate is released, and ignores the cancellation token, as a read
    // that has already returned to the reader's continuation does.
    sealed class IgnoreCancellationStream(Stream inner, TestGate gate) : DelegatingStream(inner)
    {
        public int CloseCount { get; private set; }

        public override ValueTask DisposeAsync()
        {
            CloseCount++;
            return base.DisposeAsync();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            gate.MarkEntered();
            await gate.WaitForReleaseAsync(CancellationToken.None);
            return await Inner.ReadAsync(buffer, CancellationToken.None).AsTask();
        }
    }

    // A clock whose timers behave as a real timer does at disposal: DisposeAsync finishes only when
    // no callback is running. The first callback to run is held on CallbackEntered's gate.
    sealed class CallbackDrainingClock(CancellationToken testToken) : FakeTimeProvider
    {
        readonly TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TestGate CallbackEntered { get; } = new();

        public TestGate DisposeEntered { get; } = new();

        public Task TimerCreated => _created.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new CallbackDrainingTimer(this, callback, testToken);
            timer.Attach(base.CreateTimer(timer.Run, state, dueTime, period));
            _created.TrySetResult();
            return timer;
        }
    }

    sealed class CallbackDrainingTimer(CallbackDrainingClock clock, TimerCallback callback, CancellationToken testToken) : ITimer
    {
        readonly Lock _gate = new();
        readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ITimer _inner = null!;
        int _running;

        public void Attach(ITimer inner) => _inner = inner;

        public void Run(object? state)
        {
            lock (_gate)
            {
                _running++;
            }

            try
            {
                clock.CallbackEntered.MarkEntered();
                clock.CallbackEntered.WaitForRelease(testToken);
                callback(state);
            }
            finally
            {
                lock (_gate)
                {
                    _running--;
                    if (_running == 0)
                    {
                        _idle.TrySetResult();
                    }
                }
            }
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => _inner.Change(dueTime, period);

        public void Dispose() => _inner.Dispose();

        public async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().AsTask();
            clock.DisposeEntered.MarkEntered();
            lock (_gate)
            {
                if (_running == 0)
                {
                    _idle.TrySetResult();
                }
            }

            await _idle.Task;
        }
    }
}
