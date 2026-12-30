namespace MFTLib.Index;

internal sealed partial class ScanBlock
{
    internal readonly record struct RoutedChanges(IndexView View, IReadOnlyList<FileChange> Changes);

    // WriteGate orders this snapshot against attach and publication. Every entry is rebound here,
    // while its receiving view still names the mapping on which this batch was applied.
    List<RoutedChanges> RouteLocked(IReadOnlyList<FileChange> changes)
    {
        var bindings = new List<(IndexView View, RootBlock Block, List<FileChange> Changes)>();
        foreach (var view in Context.ViewsSnapshot())
        {
            if (view.Block is { } block)
            {
                bindings.Add((view, block, []));
            }
        }
        foreach (var change in changes)
        {
            string? foldedPath = null;
            string? foldedPreviousPath = null;
            foreach (var binding in bindings)
            {
                if (Contains(binding.Block, change, ref foldedPath, ref foldedPreviousPath))
                {
                    binding.Changes.Add(change with { Entry = change.Entry.WithRootBlock(binding.Block) });
                }
            }
        }
        return bindings.Select(binding => new RoutedChanges(binding.View, binding.Changes)).ToList();
    }

    static bool Contains(RootBlock block, FileChange change, ref string? foldedPath, ref string? foldedPreviousPath)
    {
        if (!block.View.IsDirectoryView)
        {
            return true;
        }
        if (change.Path is { } path &&
            RootPathMatcher.TryMatch(block.Kind, block.MatchableRootDirectoryPath, path, ref foldedPath, out _))
        {
            return true;
        }
        return change.PreviousPath is { } previous &&
            RootPathMatcher.TryMatch(block.Kind, block.MatchableRootDirectoryPath, previous, ref foldedPreviousPath, out _);
    }
}
