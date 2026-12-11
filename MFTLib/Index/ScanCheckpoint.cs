using System.Runtime.CompilerServices;

namespace MFTLib.Index;

/// <summary>
///     The single cancellation cadence for every row scan and posting pass: the first step is a checkpoint,
///     then one every <see cref="QueryCancellation.Interval" /> examined units, rejected rows and stale postings included.
/// </summary>
struct ScanCheckpoint
{
    readonly CancellationToken _cancellationToken;
#if QUERY_TEST_INSTRUMENTATION
    readonly Action? _checkpointObserver;
#endif
    uint _stepsUntilCheck;

    internal ScanCheckpoint(CancellationToken cancellationToken
#if QUERY_TEST_INSTRUMENTATION
        , Action? checkpointObserver = null
#endif
    )
    {
        _cancellationToken = cancellationToken;
#if QUERY_TEST_INSTRUMENTATION
        _checkpointObserver = checkpointObserver;
#endif
        _stepsUntilCheck = 1;
    }

    /// <summary>Counts one examined row, posting entry, or candidate, checking the token when the interval is due.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Step()
    {
        if (--_stepsUntilCheck == 0)
        {
            CheckAndReset();
        }
    }

    /// <summary>Checks the token now.</summary>
    internal readonly void Check()
    {
#if QUERY_TEST_INSTRUMENTATION
        _checkpointObserver?.Invoke();
#endif
        _cancellationToken.ThrowIfCancellationRequested();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void CheckAndReset()
    {
        Check();
        _stepsUntilCheck = QueryCancellation.Interval;
    }
}
