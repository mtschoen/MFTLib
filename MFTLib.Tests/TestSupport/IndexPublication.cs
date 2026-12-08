using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>Observes an actual publication leaving the write gate, without assuming a synchronous rescan prefix.</summary>
static class IndexPublication
{
    internal static Task ObserveNextAsync(FileIndex index, CancellationToken cancellationToken)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = index.Hooks.PublishInsideWriteGate;
        index.Hooks.PublishInsideWriteGate = () =>
        {
            previous?.Invoke();
            entered.TrySetResult();
        };
        return AfterWriteGateAsync(index, entered.Task, cancellationToken);
    }

    static async Task AfterWriteGateAsync(FileIndex index, Task entered, CancellationToken cancellationToken)
    {
        await entered.WaitAsync(cancellationToken);
        await index.WaitForRootWriteGateForTest(cancellationToken);
        index.ReleaseRootWriteGateForTest();
    }
}
