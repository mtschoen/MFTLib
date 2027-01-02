using System.Diagnostics;
using System.Globalization;
using MFTLib.Index;

namespace Benchmark;

public partial class BenchmarkRunner
{
    int RunIndexFlush(string[] arguments)
    {
        if (arguments is not ["--synthetic", var count, "--directory", var parent] ||
            !uint.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var rows) ||
            rows is < GrowthSyntheticVolume.MinimumRows or > 50_000_000 || !Directory.Exists(parent))
        {
            _output.WriteLine("Usage: Benchmark.exe index-flush --synthetic N --directory <existing-directory> (10 to 50,000,000 slots)");
            return 1;
        }

        var volume = new GrowthSyntheticVolume(rows);
        using var process = Process.GetCurrentProcess();
        var directory = Directory.CreateDirectory(Path.Combine(parent, $"mftlib-index-flush-{Guid.NewGuid():N}"));
        try
        {
            using var block = volume.CreateBlock(Path.Combine(directory.FullName, "T-0000000000000000.mlix"));
            var writer = new BlockWriter(block);
            var fillStarted = ReadFlushClock(process);
            volume.Fill(writer);
            var fillEnded = ReadFlushClock(process);

            FlushClock? viewStarted = null;
            var commitStarted = default(FlushClock);
            FlushClock? markStarted = null;
            // Observe the actual completion path, including range iteration and retry, without substituting any I/O.
            var windowsFlush = block.Hooks._flushViewRange;
            block.Hooks._flushViewRange = (start, end) =>
            {
                viewStarted ??= ReadFlushClock(process);
                return windowsFlush(start, end);
            };
            var unixFlush = block.Hooks._synchronizeViewRange;
            block.Hooks._synchronizeViewRange = (start, end, flags) =>
            {
                viewStarted ??= ReadFlushClock(process);
                return unixFlush(start, end, flags);
            };
            var flushFile = block.Hooks._flushFile;
            block.Hooks._flushFile = () =>
            {
                commitStarted = ReadFlushClock(process);
                flushFile();
                markStarted = ReadFlushClock(process);
            };

            var completionStarted = ReadFlushClock(process);
            writer.Complete(DateTime.UnixEpoch, null);
            var completionEnded = ReadFlushClock(process);

            if (viewStarted is not { } view || markStarted is not { } mark ||
                !block.Header.Flags.HasFlag(BlockFlags.Complete) || block.Header.LiveRowCount != volume.InitialLiveRows)
            {
                throw new InvalidOperationException("Synthetic block did not finish persisted completion.");
            }

            _output.WriteLine($"Synthetic slots: {rows}; Live rows: {block.Header.LiveRowCount}; File bytes: {block.Length}");
            WriteFlushPhase("Fill", fillStarted, fillEnded);
            WriteFlushPhase("Postings and stamp", completionStarted, view);
            WriteFlushPhase("View flush", view, commitStarted);
            WriteFlushPhase("File commit", commitStarted, mark);
            WriteFlushPhase("Header mark", mark, completionEnded);
            WriteFlushPhase("Persistence total", view, completionEnded);
            WriteFlushPhase("Completion total", completionStarted, completionEnded);
            return 0;
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    FlushClock ReadFlushClock(Process process) => new(_timeProvider.GetTimestamp(), process.TotalProcessorTime);

    void WriteFlushPhase(string phase, FlushClock start, FlushClock end)
    {
        var wall = _timeProvider.GetElapsedTime(start.Timestamp, end.Timestamp).TotalMilliseconds;
        var cpu = (end.ProcessorTime - start.ProcessorTime).TotalMilliseconds;
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{phase}: {wall:F3} ms wall; {cpu:F3} ms CPU"));
    }

    readonly record struct FlushClock(long Timestamp, TimeSpan ProcessorTime);
}
