using MFTLib.Index;

namespace SampleProgram.Direct;

/// <summary>
///     Ranks files by last observed size, including estimates, in one pass with a bounded heap.
///     One row per file gives a file with several hard links one place in the list.
/// </summary>
static class LargestFiles
{
    internal static IReadOnlyList<FileEntry> Find(FileIndex index, int count, FileEntry? under,
        CancellationToken cancellationToken, Action<int>? resultAssembledForTest = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        cancellationToken.ThrowIfCancellationRequested();
        if (count == 0)
        {
            return [];
        }

        // A min-heap of the best so far: once it holds count entries, each larger row evicts the smallest.
        var best = new PriorityQueue<FileEntry, long>();
        var files = new SearchQuery(null) { Subtree = under, IsDirectory = false, OneRowPerFile = true };
        foreach (var row in index.EnumerateRows(files, cancellationToken))
        {
            if (row.LastObservedSize is not { } size)
            {
                continue;
            }

            if (best.Count < count)
            {
                best.Enqueue(row.ToEntry(), size);
            }
            else if (best.TryPeek(out _, out var smallest) && size > smallest)
            {
                best.EnqueueDequeue(row.ToEntry(), size);
            }
        }

        var largestFirst = new FileEntry[best.Count];
        for (var position = largestFirst.Length - 1; position >= 0; position--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            largestFirst[position] = best.Dequeue();
            // Per-call observation lets tests cancel during assembly without clocks or shared state.
            resultAssembledForTest?.Invoke(largestFirst.Length - position);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return largestFirst;
    }
}
