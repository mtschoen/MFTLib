using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

/// <summary>
///     A scan of one volume lost its journal catch-up: the journal proved that the cursor armed
///     before the scan could no longer be read when the scan finished, so the scan's block is
///     complete but cannot be watched from its cursor. Carried by a
///     <see cref="WatchFaultKind.CatchUpLost" /> fault after every such scan, and returned in
///     <see cref="RootOperationResult.Exception" /> by <see cref="FileIndex.RescanAsync" /> when the scan operation stops retrying.
///     The exception names no volume and carries no recovery classification:
///     <see cref="WatchFault.Volume" /> names the volume, <see cref="WatchFault.IsRecovering" /> says
///     whether another scan follows the fault, and the volume's
///     <see cref="RootWatchStatus.IsRecoveryStopped" /> and <see cref="RootWatchStatus.CheckpointLoss" />
///     carry the recovery decision and the journal's proof.
/// </summary>
[SuppressMessage("Roslynator", "RCS1194",
    Justification = "Only the library raises this, from one site that supplies the message; " +
                    "the other standard constructors have no caller.")]
public sealed class JournalCatchUpLostException : Exception
{
    /// <summary>Records one lost catch-up.</summary>
    /// <param name="message">What was lost and what happens next.</param>
    internal JournalCatchUpLostException(string message)
        : base(message)
    {
        ArgumentNullException.ThrowIfNull(message);
    }
}
