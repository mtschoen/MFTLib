namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Runs the finalizers of what is already unreachable (docs/test-isolation.md, "Object lifetime"). The caller drops
///     its references in a non-inlined method first.
/// </summary>
static class Finalization
{
    /// <summary>Collects every generation and waits until the finalizers it queued have run.</summary>
    public static void CollectAndFinalize()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }
}
