#if QUERY_TEST_INSTRUMENTATION
namespace MFTLib.Index;

sealed partial class BlockFile
{
    long _nameRegionAccessCount;
    long _chainLinkVisitCount;

    /// <summary>
    ///     Counts accesses to the name entry, bucket, byte-pool and posting regions. Incremented without atomics:
    ///     exact under one thread and approximate under concurrency. Tests assert that opening a block touches none of
    ///     them.
    /// </summary>
    internal long NameRegionAccessCount => Volatile.Read(ref _nameRegionAccessCount);

    /// <summary>
    ///     Counts every hash-chain link a walk visits, tag-rejected links included. Plain increments, exact under one
    ///     thread. Tests assert that interning does work proportional to the names added, not to the chain length.
    /// </summary>
    internal long ChainLinkVisitCount => Volatile.Read(ref _chainLinkVisitCount);

    partial void CountNameRegionAccess() => _nameRegionAccessCount++;

    internal void CountChainLinkVisit() => _chainLinkVisitCount++;
}
#endif
