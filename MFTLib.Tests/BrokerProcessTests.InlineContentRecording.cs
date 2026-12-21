using MFTLibTestExtensions;

namespace MFTLib.Tests;

public partial class BrokerProcessTests
{
    sealed class PartialPrefixReadStream(Stream inner, int chunkedReadCount, int maximumBytesPerRead) : DelegatingStream(inner)
    {
        int _remainingChunkedReads = chunkedReadCount;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var limit = Interlocked.Decrement(ref _remainingChunkedReads) >= 0
                ? Math.Min(buffer.Length, maximumBytesPerRead)
                : buffer.Length;
            return Inner.ReadAsync(buffer[..limit], cancellationToken);
        }
    }

    sealed class InlineContentReadRecorder
    {
        readonly ChannelMilestones[] _channels = [new(), new()];
        long _lastStep;
        int _controlOpenChannels;
        int _openedOperationStreams;

        public ChannelMilestones Channel(int index) => _channels[index];

        public void Start()
        {
            Volatile.Write(ref _lastStep, 0L);
        }

        // Milestones are ordered by step number, not by elapsed time: the report says which came first.
        public long NextStep() => Interlocked.Increment(ref _lastStep);

        public Stream WrapClientStream(string pipeName, Stream inner)
        {
            if (pipeName == InMemoryBrokerPipes.ControlPipeName)
            {
                return new ControlWriteRecordingStream(inner, this);
            }

            var channelIndex = Interlocked.Increment(ref _openedOperationStreams) - 1;
            return channelIndex < _channels.Length
                ? new OperationRecordingStream(inner, this, _channels[channelIndex])
                : inner;
        }

        public void RecordControlOpenChannelStart(long step)
        {
            var channelIndex = Interlocked.Increment(ref _controlOpenChannels) - 1;
            if (channelIndex < _channels.Length)
            {
                _channels[channelIndex].RecordOpenChannelWriteStart(step);
            }
        }
    }

    sealed class ChannelMilestones
    {
        const long NotReached = -1;
        long _openChannelWriteStartStep = NotReached;
        long _firstOperationWriteStartStep = NotReached;
        long _requestFlushedStep = NotReached;
        long _firstBatchReceivedStep = NotReached;
        long _completedReceivedStep = NotReached;

        public bool HasOpenChannelWriteStarted => Interlocked.Read(ref _openChannelWriteStartStep) != NotReached;
        public bool HasFirstOperationWriteStarted => Interlocked.Read(ref _firstOperationWriteStartStep) != NotReached;
        public bool HasRequestFlushed => Interlocked.Read(ref _requestFlushedStep) != NotReached;
        public bool HasFirstBatchReceived => Interlocked.Read(ref _firstBatchReceivedStep) != NotReached;
        public bool HasCompletedReceived => Interlocked.Read(ref _completedReceivedStep) != NotReached;

        public void RecordOpenChannelWriteStart(long step) =>
            Interlocked.CompareExchange(ref _openChannelWriteStartStep, step, NotReached);

        public void RecordFirstOperationWriteStart(long step) =>
            Interlocked.CompareExchange(ref _firstOperationWriteStartStep, step, NotReached);

        public void RecordRequestFlushed(long step) =>
            Interlocked.CompareExchange(ref _requestFlushedStep, step, NotReached);

        public void RecordFirstBatchReceived(long step) =>
            Interlocked.CompareExchange(ref _firstBatchReceivedStep, step, NotReached);

        public void RecordCompletedReceived(long step) =>
            Interlocked.CompareExchange(ref _completedReceivedStep, step, NotReached);
    }

    sealed class ControlWriteRecordingStream(Stream inner, InlineContentReadRecorder recorder) : DelegatingStream(inner)
    {
        FrameStreamScanner _scanner = new(recorder, (kind, startedStep) =>
        {
            if (kind == BrokerFrameKind.OpenChannel)
            {
                recorder.RecordControlOpenChannelStart(startedStep);
            }
        }, frameCompleted: null);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _scanner.Advance(buffer.Span);
            return Inner.WriteAsync(buffer, cancellationToken);
        }
    }

    sealed class OperationRecordingStream(Stream inner, InlineContentReadRecorder recorder, ChannelMilestones milestones)
        : DelegatingStream(inner)
    {
        FrameStreamScanner _scanner = new(recorder, frameStarted: null, (kind, completedStep) =>
        {
            if (kind == BrokerFrameKind.InlineContentBatch)
            {
                milestones.RecordFirstBatchReceived(completedStep);
            }
            else if (kind == BrokerFrameKind.InlineContentCompleted)
            {
                milestones.RecordCompletedReceived(completedStep);
            }
        });

        bool _wroteRequest;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            milestones.RecordFirstOperationWriteStart(recorder.NextStep());
            await Inner.WriteAsync(buffer, cancellationToken);
            Volatile.Write(ref _wroteRequest, true);
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await Inner.FlushAsync(cancellationToken);
            if (Volatile.Read(ref _wroteRequest))
            {
                milestones.RecordRequestFlushed(recorder.NextStep());
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await Inner.ReadAsync(buffer, cancellationToken);
            if (count > 0)
            {
                _scanner.Advance(buffer.Span[..count]);
            }

            return count;
        }
    }

    struct FrameStreamScanner(InlineContentReadRecorder recorder,
        Action<BrokerFrameKind, long>? frameStarted,
        Action<BrokerFrameKind, long>? frameCompleted)
    {
        int _headerBytes;
        uint _headerAccumulator;
        int _remainingBytes;
        bool _awaitingKind;
        bool _malformed;
        long _frameStartStep;
        BrokerFrameKind _currentKind;

        public void Advance(ReadOnlySpan<byte> data)
        {
            var index = 0;
            while (!_malformed && index < data.Length)
            {
                if (_headerBytes < sizeof(int))
                {
                    ConsumeHeaderByte(data[index++]);
                    continue;
                }

                if (_awaitingKind)
                {
                    _currentKind = (BrokerFrameKind)data[index];
                    _awaitingKind = false;
                    frameStarted?.Invoke(_currentKind, _frameStartStep);
                }

                var consumed = Math.Min(_remainingBytes, data.Length - index);
                index += consumed;
                _remainingBytes -= consumed;
                if (_remainingBytes == 0)
                {
                    frameCompleted?.Invoke(_currentKind, recorder.NextStep());
                    _headerBytes = 0;
                }
            }
        }

        void ConsumeHeaderByte(byte nextByte)
        {
            if (_headerBytes == 0)
            {
                _frameStartStep = recorder.NextStep();
                _headerAccumulator = 0;
            }

            _headerAccumulator |= (uint)nextByte << (_headerBytes * 8);
            _headerBytes++;
            if (_headerBytes < sizeof(int))
            {
                return;
            }

            var totalLength = (int)_headerAccumulator;
            if (totalLength < 1 || totalLength > BrokerFrameStream.MaximumFrameLength)
            {
                _malformed = true;
                return;
            }

            _remainingBytes = totalLength;
            _awaitingKind = true;
        }
    }
}
