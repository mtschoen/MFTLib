namespace MFTLib.Index;

sealed partial class BlockWriter
{
    internal WriterHooks Hooks { get; } = new();

    /// <summary>Per-writer test hooks for publication and racing disposal.</summary>
    internal sealed class WriterHooks
    {
        internal Action? _rowCaptured;
        internal Action? _completeAccessTaken;

        /// <summary>
        ///     Observes the block after each store of a journal change, so a test can take the image a process killed at
        ///     that point would leave. The row scan path never raises it.
        /// </summary>
        internal Action? _stored;

        /// <summary>Observes a posting about to be appended for a row, with block access held.</summary>
        internal Action<uint>? _beforePostingAppend;

#if QUERY_TEST_INSTRUMENTATION
        /// <summary>
        ///     Observes a row write after its sequence store and before its first column store, with block access held.
        ///     Compiled only into instrumented builds: this is the per-row scan path.
        /// </summary>
        internal Action? _afterSequencePublished;
#endif
    }
}
