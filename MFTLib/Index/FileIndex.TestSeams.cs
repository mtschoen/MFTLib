using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

public sealed partial class FileIndex
{
    /// <summary>A test seam: takes the root's write gate, as a batch or a commit would.</summary>
    internal Task WaitForRootWriteGateForTest(CancellationToken cancellationToken) =>
        _view.Scan.Context.WriteGate.WaitAsync(cancellationToken);

    /// <summary>A test seam: releases the write gate <see cref="WaitForRootWriteGateForTest" /> took.</summary>
    internal void ReleaseRootWriteGateForTest() => _view.Scan.Context.WriteGate.Release();

    /// <summary>
    ///     A test seam: true when neither the root's lifecycle gate nor its write gate is held.
    ///     Takes each without waiting and releases it again.
    /// </summary>
    internal bool AreRootGatesFreeForTest()
    {
        var runtime = _view.Scan;
        var free = true;
        foreach (var gate in new[] { runtime.Context.LifecycleGate, runtime.Context.WriteGate })
        {
            if (gate.Wait(0, CancellationToken.None))
            {
                gate.Release();
            }
            else
            {
                free = false;
            }
        }

        return free;
    }

    /// <summary>
    ///     A test observation: the completion of the root's current recovery ticket, when it has one.
    ///     Exposes exact recovery ticket completion identity under the state lock. Complements <see cref="IndexHooks" />.
    /// </summary>
    internal bool TryGetRecoveryCompletionForTest([NotNullWhen(true)] out Task? completion)
    {
        var runtime = _view.Scan;
        lock (StateLock)
        {
            completion = runtime.Watch.RecoveryTicketLocked?.Completion;
            return completion is not null;
        }
    }

    /// <summary>A test observation: the task of the attempt the root's pending consumer start waits for.</summary>
    internal Task PendingStartAttemptForTest()
    {
        lock (StateLock)
        {
            return (_view.Scan.Watch.PendingStartAttemptLocked ??
                    throw new InvalidOperationException("No consumer start is pending.")).Task;
        }
    }

    /// <summary>A test observation: the background flush of the root's latest watch growth into its canonical slot.</summary>
    internal Task GrowthFlushForTest() => _view.Scan.Block.LastGrowthFlush;

    /// <summary>
    ///     A test seam: the hooks of the volume scan this index's root currently reads, which are its creator's;
    ///     an index attached to a sibling's shared scan reaches the sibling's hooks here, not its own.
    /// </summary>
    internal IndexHooks ScanHooksForTest => _view.Scan.Context.Hooks;
}
