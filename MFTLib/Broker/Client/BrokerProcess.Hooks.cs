namespace MFTLib;

sealed partial class BrokerProcess
{
    /// <summary>Observations and substitutions owned by this process alone.</summary>
    internal ProcessHooks Hooks { get; }

    internal sealed class ProcessHooks(BrokerProcess process)
    {
        /// <summary>Reads the reservation table while holding the process state lock.</summary>
        internal int PendingRequestCount
        {
            get
            {
                lock (process._gate)
                {
                    return process._pending.Count;
                }
            }
        }

        /// <summary>
        /// Runs with the control write semaphore held, before the caller cancellation check;
        /// no process state lock is held. Must not throw or wait for another control writer.
        /// </summary>
        internal Action? AfterControlWriteLockAcquired { get; set; }

        /// <summary>
        ///     The most requests one inline content chunk, and so one channel's request frame, carries:
        ///     <see cref="BrokerProtocol.MaximumInlineContentRequestsPerFrame" /> unless lowered, so a test crosses a
        ///     chunk boundary with a few requests instead of a full 16 MiB frame of them.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is below one or above the frame maximum.</exception>
        internal int InlineContentRequestsPerChunk
        {
            get;
            set
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(value, BrokerProtocol.MaximumInlineContentRequestsPerFrame);
                field = value;
            }
        } = BrokerProtocol.MaximumInlineContentRequestsPerFrame;
    }
}
