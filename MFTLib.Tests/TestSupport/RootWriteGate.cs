using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

static class RootWriteGate
{
    /// <summary>
    ///     Waits for the root write gate, releases it at once, and so proves any write that held it has finished. A wait
    ///     that is cancelled still releases the gate if it is later granted.
    /// </summary>
    internal static async Task DrainAsync(FileIndex index, CancellationToken cancellationToken)
    {
        var waitTask = index.WaitForRootWriteGateForTest(cancellationToken);
        try
        {
            await waitTask.WaitAsync(cancellationToken);
            index.ReleaseRootWriteGateForTest();
        }
        catch
        {
            _ = waitTask.ContinueWith(task =>
            {
                if (task.Status == TaskStatus.RanToCompletion)
                {
                    index.ReleaseRootWriteGateForTest();
                }
            }, TaskScheduler.Default);
            throw;
        }
    }
}
