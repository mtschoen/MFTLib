using System.Runtime.CompilerServices;
using MFTLib.Index;

namespace MFTLibTestExtensions;

/// <summary>
///     Wakes waiters on each step of one volume scan's watch pump. Installed once per scan's hooks and never
///     removed; a step completes the current signal and replaces it, so a waiter that took a signal before it
///     checked its condition cannot miss the step that changes the answer.
/// </summary>
sealed class WatchPumpSignal
{
    static readonly ConditionalWeakTable<FileIndex.IndexHooks, WatchPumpSignal> Signals = new();
    static readonly Lock InstallGate = new();

    TaskCompletionSource _next = NewSignal();

    /// <summary>Completes on the next pump step after it was read.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    public static WatchPumpSignal For(FileIndex index)
    {
        var hooks = index.ScanHooksForTest;
        lock (InstallGate)
        {
            if (!Signals.TryGetValue(hooks, out var signal))
            {
                signal = new WatchPumpSignal();
                Signals.Add(hooks, signal);
                hooks.WatchPumpStep += signal.Pulse;
            }

            return signal;
        }
    }

    void Pulse() => Interlocked.Exchange(ref _next, NewSignal()).TrySetResult();

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
