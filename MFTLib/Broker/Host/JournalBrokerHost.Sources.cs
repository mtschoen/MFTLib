namespace MFTLib;

/// <summary>The production volume access <see cref="CreateDefault(TimeProvider)" /> wires.</summary>
sealed partial class JournalBrokerHost
{
    /// <summary>Creates the host that scans, reads and watches real volumes through the live volume access of MFTLib itself.</summary>
    /// <param name="timeProvider">The clock of every host timeout and heartbeat.</param>
    /// <returns>A host whose volume access needs the elevation that raw volume handles require.</returns>
    internal static JournalBrokerHost CreateDefault(TimeProvider timeProvider)
    {
        return new JournalBrokerHost(LiveVolumeAccess.Instance, timeProvider);
    }
}
