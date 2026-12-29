using System.Diagnostics.CodeAnalysis;
using MFTLib;
using MFTLib.Index;

namespace SampleProgram.Watch;

partial class SampleHost
{
    void WriteResults(string operation, IEnumerable<RootOperationResult> results)
    {
        foreach (var result in results)
        {
            var detail = result.Exception switch
            {
                JournalCheckpointUnresumableException => " (rescan this root if automatic recovery is not already replacing its block)",
                { } exception => $" ({exception.Message})",
                null => string.Empty
            };
            _output.WriteLine($"  {operation} {result.Root.ToString()}: {result.Outcome}{detail}");
        }
    }

    // A cached open adds where the block came from, the watch state and any lost checkpoint to the status line.
    void WriteRootDetail(RootStatus status)
    {
        WriteStatus(status);
        var block = RequireReadyBlock(status);
        _output.WriteLine($"Cache {status.Root}: block {block.Origin}, location {block.CacheLocation?.ToString() ?? "none"}, scanned {block.ScanTimestamp:u}, capacity exhausted {block.IsCapacityExhausted}");
        _output.WriteLine($"Watch: {status.Watch.State} v{status.Watch.Version}, requested {status.Watch.IsRequested}; recovery stopped {status.Watch.IsRecoveryStopped}; denied subtrees {block.AccessDeniedSubtreeCount}{(status.Watch.FailureMessage is { } failure ? $"; {failure}" : string.Empty)}");
        if (status.Watch.CheckpointLoss is { } loss)
        {
            _output.WriteLine($"Checkpoint lost on {loss.Volume}: {loss.Cause} during {loss.DetectedDuring}; {loss.BytesBehind} bytes behind, journal {loss.JournalSettings.MaximumSize}/{loss.JournalSettings.AllocationDelta}, {loss.SizeThatWouldHaveRetained} would have kept it");
            if (loss.GrowthTargetRefusalReason is { } reason)
            {
                _output.WriteLine($"Journal growth target unavailable: {reason}");
            }
        }
    }

    // With both sizes it grows the journal through the broker; with neither it reports the settings the drive has.
    [SuppressMessage("Interoperability", "CA1416", Justification = "A broker session, which the journal needs first, is only created on Windows")]
    async Task WriteJournalAsync(BrokerSession session, FileIndex index, VolumeKey volume, WatchArguments parsed, CancellationToken cancellationToken)
    {
        if (parsed.MaximumSize is { } maximum && parsed.AllocationDelta is { } delta)
        {
            var growth = await session.GrowUsnJournalAsync(
                volume,
                new UsnJournalSettings { MaximumSize = maximum, AllocationDelta = delta },
                cancellationToken,
                parsed.AllowAboveMaximumRecommendedSize).ConfigureAwait(false);
            var settings = growth.JournalSettings;
            await _output.WriteLineAsync(
                $"Journal {volume}: {growth.Outcome}, requested {growth.RequestedMaximumSize}, maximum recommended {growth.MaximumRecommendedSize}, maximum size {settings.MaximumSize}, allocation delta {settings.AllocationDelta}")
                .ConfigureAwait(false);
            return;
        }

        var current = index.QueryUsnJournalSettings();
        if (parsed.MaximumRecommended)
        {
            var maximumRecommended = UsnJournalSettings.QueryMaximumRecommendedSize(volume);
            await _output.WriteLineAsync(
                $"Journal {volume}: maximum size {current.MaximumSize}, allocation delta {current.AllocationDelta}, maximum recommended {maximumRecommended}")
                .ConfigureAwait(false);
            return;
        }

        await _output.WriteLineAsync($"Journal {volume}: maximum size {current.MaximumSize}, allocation delta {current.AllocationDelta}").ConfigureAwait(false);
    }

    // Lists the cached blocks of the drives named (all when none) in the cache directory, and removes them with --clear.
    int RunCache(WatchArguments parsed)
    {
        var exitCode = 0;
        var directory = parsed.CacheDirectory ?? string.Empty;
        var roots = parsed.Roots.Count == 0 ? null : parsed.Roots.ToArray();
        foreach (var block in CacheDirectory.InspectCached(directory, roots, rejection => _output.WriteLine($"  rejected {rejection.Path}: {rejection.Message}")))
        {
            _output.WriteLine($"{block.File.Root}: {block.File.Path} (serial {block.File.VolumeSerial:X16}, root {block.RootDirectory}), {block.Availability}{(block.Validation is { } reason ? $" ({reason})" : "")}, {block.File.Size} bytes, {block.ProducerKind}, tag {block.CacheTag}, written {block.File.LastWriteTime:u}");
        }

        if (parsed.Clear)
        {
            foreach (var result in CacheDirectory.DeleteCached(directory, roots))
            {
                _output.WriteLine($"  {result.File.Root}: {result.Outcome}{(result.FailureMessage is { } reason ? $" ({reason})" : string.Empty)}");
                if (result.Outcome != CachedBlockDeletionOutcome.Deleted)
                {
                    exitCode = 1;
                }
            }
        }

        return exitCode;
    }

    int WriteElevationStatus()
    {
        _output.WriteLine($"Process: {Environment.ProcessPath}");
        _output.WriteLine($"Elevated: {_isElevated()}; can self-elevate: {_canSelfElevate()}; unattended: {IsUnattended()}");
        return 0;
    }
}
