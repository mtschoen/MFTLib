using MFTLib.Index;
using MFTLibTestExtensions;

namespace MFTLib.Tests.Index;

public sealed partial class FileIndexPartialCanonicalBlockTests
{
    sealed class CancelingProgress(CancellationTokenSource cancellation, Task<CancellationToken> producerCancellation,
        CancellationToken testToken)
        : IProgress<IndexScanProgress>
    {
        public void Report(IndexScanProgress value)
        {
            if (value.Phase != IndexScanPhase.Enumerating)
            {
                return;
            }

            // Caller cancellation only stops the view's wait. Keep production here until
            // last-detach teardown cancels its separate token, before it can complete the block.
            TestGate.WaitSynchronously(producerCancellation, testToken);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = producerCancellation.GetAwaiter().GetResult().Register(() => stopped.TrySetResult());
            cancellation.Cancel();
            TestGate.WaitSynchronously(stopped.Task, testToken);
        }
    }
}
