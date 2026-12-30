namespace MFTLib.Index;

internal sealed partial class VolumeScan
{
    // I4 Publication: bindings are built under WriteGate, outside StateLock; the scan
    // and all view handles are then swapped together under StateLock.
    (IndexView View, RootBlock Block)[] BindViews(MappedBlock mapped)
    {
        var views = Context.ViewsSnapshot();
        var bindings = new List<(IndexView, RootBlock)>(views.Length);
        foreach (var view in views)
        {
            Context.ClosingToken.ThrowIfCancellationRequested();
            bindings.Add((view, view.BindBlock(mapped)));
        }
        return [.. bindings];
    }

    static void PublishBindingsLocked((IndexView View, RootBlock Block)[] bindings)
    {
        foreach (var (view, bound) in bindings)
        {
            view.Block = bound;
        }
    }
}
