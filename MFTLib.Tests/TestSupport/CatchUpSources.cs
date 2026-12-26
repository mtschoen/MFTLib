using MFTLib.Index;

namespace MFTLib.Tests.TestSupport;

/// <summary>Fake catch-up sources that honor the bounded-read contract of <see cref="IVolumeAccess.ReadJournal" />.</summary>
static class CatchUpSources
{
    /// <summary>
    ///     Returns <paramref name="entries" /> and advances to <paramref name="tip" /> from any other
    ///     cursor; from the tip itself it returns nothing and the tip unchanged. Catch-up ends on reaching the
    ///     target the host queried after the scan, so when that target is in the same journal at or below
    ///     <paramref name="tip" />, a catch-up armed elsewhere ends after its first read and makes no empty one.
    /// </summary>
    public static Func<VolumeKey, UsnJournalCursor, int, (UsnJournalEntry[] Entries, UsnJournalCursor Updated)> ToTip(
        UsnJournalCursor tip, params UsnJournalEntry[] entries)
    {
        return (_, since, _) => since == tip ? ([], since) : (entries, tip);
    }
}
