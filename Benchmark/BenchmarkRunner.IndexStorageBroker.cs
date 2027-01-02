using System.Buffers;
using MFTLib;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    sealed class MemoryBrokerFrames
    {
        readonly ArrayBufferWriter<byte> _bytes = new();
        internal byte[] Bytes => _bytes.WrittenSpan.ToArray();

        internal void Capacity(uint capacity) => Write(new LinkCapacityFrame(capacity));
        internal void Batch(MftScannedLink[] links, string[] names) => Write(new LinkBatchFrame(links, names));
        void Write(BrokerFrame frame) => BrokerProtocol.Write(_bytes, frame);

        internal bool TryRead(ref int offset, out BrokerFrame? frame)
        {
            if (offset == _bytes.WrittenCount)
            {
                frame = null;
                return false;
            }
            frame = BrokerProtocol.ReadFrame(_bytes.WrittenSpan[offset..], out var consumed);
            offset += consumed;
            return true;
        }
    }

    sealed class BrokerBatchingSink(MemoryBrokerFrames frames) : IMftLinkRowSink
    {
        const int MaximumBatchBytes = 1 << 20;
        readonly List<MftScannedLink> _links = [];
        readonly List<string> _names = [];
        int _bytes = sizeof(int);

        public WriteRefusal TryAddLink(BlockWriter writer, BlockAccessScope access, in MftScannedLink link,
            ReadOnlySpan<char> name)
        {
            var bytes = 14 + name.Length * 2;
            if (_links.Count > 0 && _bytes + bytes > MaximumBatchBytes)
            {
                Flush();
            }
            _links.Add(link);
            _names.Add(name.ToString());
            _bytes += bytes;
            if (_bytes >= MaximumBatchBytes)
            {
                Flush();
            }
            return WriteRefusal.None;
        }

        internal void Flush()
        {
            if (_links.Count == 0)
            {
                return;
            }
            frames.Batch([.. _links], [.. _names]);
            _links.Clear();
            _names.Clear();
            _bytes = sizeof(int);
        }
    }
}
