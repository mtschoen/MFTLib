using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>Subscribes a test to the faults <see cref="FileIndex.WatchChanged" /> carries, ignoring events without one.</summary>
static class WatchFaultSubscription
{
    /// <summary>Runs <paramref name="handler" /> inside the delivery of every event that carries a fault.</summary>
    public static void OnWatchFault(this FileIndex index, Action<WatchFault> handler) =>
        index.WatchChanged += change =>
        {
            if (change.Fault is { } fault)
            {
                handler(fault);
            }
        };
}
