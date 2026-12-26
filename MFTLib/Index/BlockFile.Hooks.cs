namespace MFTLib.Index;

sealed partial class BlockFile
{
    internal BlockHooks Hooks { get; }

    /// <summary>Per-block test hooks for disposal, view flushing, retry timing and freed-row resolution.</summary>
    internal sealed class BlockHooks(BlockFile block)
    {
        internal Action<bool>? _disposeStarted;
        internal Action<(bool Unwinding, int Hops)>? _freedRowCheckpoint;

        // Receives whether the view release flushes the view first.
        internal Action<bool>? _viewReleased;

        internal long _flushRangeBytes = FlushRangeBytes;
        internal Func<long, long, int> _flushViewRange = block.FlushViewRangeNatively;
        internal Func<long, long, int, int> _synchronizeViewRange = block.SynchronizeViewRangeNatively;
        internal Action _flushFile = block.FlushFileNatively;
        internal Func<long, long, int> _trimViewRange = block.TrimViewRangeNatively;
        internal Action<int> _pauseMilliseconds = Thread.Sleep;
        internal SpinStep _spinOnce = static (ref spinWait) => spinWait.SpinOnce();
    }
}
