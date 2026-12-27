using System.Collections.Concurrent;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

public sealed partial class FileIndexSharedWatchTests
{
    sealed class VolumeFaultDiagnostics
    {
        readonly ScriptedWatchSource _watches;
        readonly VolumeKey _volumeKey;
        readonly FileIndex _volume;
        readonly FileIndex _source;
        readonly TestContext _testContext;
        int _recoveryBeforeLifecycleGateReached;

        public VolumeFaultDiagnostics(
            ScriptedWatchSource watches,
            VolumeKey volumeKey,
            FileIndex volume,
            FileIndex source,
            FileIndex work,
            TestContext testContext)
        {
            _watches = watches;
            _volumeKey = volumeKey;
            _volume = volume;
            _source = source;
            _testContext = testContext;
            volume.OnWatchFault(VolumeFaults.Enqueue);
            source.OnWatchFault(SourceFaults.Enqueue);
            work.OnWatchFault(WorkFaults.Enqueue);
            volume.Hooks.RecoveryBeforeLifecycleGate = _ =>
            {
                Interlocked.Exchange(ref _recoveryBeforeLifecycleGateReached, 1);
                return Task.CompletedTask;
            };
        }

        public ConcurrentQueue<WatchFault> VolumeFaults { get; } = [];
        public ConcurrentQueue<WatchFault> SourceFaults { get; } = [];
        public ConcurrentQueue<WatchFault> WorkFaults { get; } = [];

        public Task<ScriptedVolumeWatch> WaitForReplacementHandoutAsync(CancellationToken cancellationToken) =>
            WaitAsync("replacement watch #2 handed out",
                _watches.WaitForStartAsync(_volumeKey, 2, CancellationToken.None),
                catchUpWait: null,
                cancellationToken);

        public Task<RootOperationResult> WaitForReplacementCatchUpAsync(CancellationToken cancellationToken)
        {
            var wait = _volume.WaitForCatchUpAsync(CancellationToken.None);
            return WaitAsync("replacement catch-up", wait, wait, cancellationToken);
        }

        // A wait abandoned through its token (the test's own, cancelled by the host timeout, or an already
        // cancelled one in the diagnostic tests) reports the recovery stage it stopped at.
        async Task<TResult> WaitAsync<TResult>(
            string waitName,
            Task<TResult> wait,
            Task<RootOperationResult>? catchUpWait,
            CancellationToken cancellationToken)
        {
            try
            {
                return await wait.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException inner) when (cancellationToken.IsCancellationRequested)
            {
                var diagnostic = Describe(waitName, wait, catchUpWait);
                _testContext.WriteLine(diagnostic);
                throw new OperationCanceledException(diagnostic, inner, cancellationToken);
            }
        }

        string Describe(string waitName, Task wait, Task<RootOperationResult>? catchUpWait)
        {
            var starts = _watches.Starts.Count(start => start.Volume == _volumeKey);
            var handouts = _watches.Watches.Count(watch => watch.Volume == _volumeKey);
            var replacementHandedOut = handouts >= 2;
            var recoveryBeforeLifecycleGateReached = Volatile.Read(ref _recoveryBeforeLifecycleGateReached) != 0;
            var volumeWatch = _volume.Status.Watch.State;
            var sourceWatch = _source.Status.Watch.State;
            return $"Gave up waiting for '{waitName}' (wait={wait.Status}): " +
                   $"faultDelivered(volume={FormatFaults(VolumeFaults)}, source={FormatFaults(SourceFaults)}), " +
                   $"recoveryBeforeLifecycleGateReached={FormatFlag(recoveryBeforeLifecycleGateReached)}, " +
                   $"starts={starts}, handouts={handouts}, watch #2 handed out={FormatFlag(replacementHandedOut)}, " +
                   $"volumeWatch={volumeWatch}, sourceWatch={sourceWatch}, " +
                   $"catchUp={FormatCatchUp(catchUpWait, volumeWatch)}.";
        }

        static string FormatFlag(bool value) => value ? "true" : "false";

        static string FormatFaults(ConcurrentQueue<WatchFault> faults)
        {
            var snapshot = faults.ToArray();
            return snapshot.Length == 0
                ? "false (0)"
                : $"true ({snapshot.Length}: {string.Join(",", snapshot.Select(static fault => fault.Kind))})";
        }

        static string FormatCatchUp(Task<RootOperationResult>? catchUpWait, WatchState watchState) =>
            catchUpWait is null
                ? $"{watchState} (wait not started)"
                : $"{watchState} (wait {catchUpWait.Status})";
    }
}
