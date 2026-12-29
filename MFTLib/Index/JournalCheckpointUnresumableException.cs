using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

/// <summary>
///     A watch start was refused because the journal can no longer resume the published block's checkpoint.
///     <see cref="FileIndex.RescanAsync" /> replaces the block; while <see cref="RootWatchStatus.State" />
///     reads <see cref="WatchState.Recovering" />, automatic recovery is already doing so.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194",
    Justification = "Only the library raises this, always with a message explaining the refusal and what to do next.")]
public sealed class JournalCheckpointUnresumableException : InvalidOperationException
{
    /// <summary>Records a refused watch start.</summary>
    /// <param name="message">Why the checkpoint cannot be resumed and what to do next.</param>
    internal JournalCheckpointUnresumableException(string message)
        : base(message)
    {
        ArgumentNullException.ThrowIfNull(message);
    }
}
