namespace MFTLib.Index;

sealed partial class BlockWriter
{
    internal WriterHooks Hooks { get; } = new();

    /// <summary>Per-writer test hooks for publication and racing disposal.</summary>
    internal sealed class WriterHooks
    {
        internal Action? _rowCaptured;
        internal Action? _completeAccessTaken;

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
