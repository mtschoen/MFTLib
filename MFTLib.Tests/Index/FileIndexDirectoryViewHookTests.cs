using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The directory view case that installs the process-wide <c>UsnJournalSettingsQuery.Dependencies</c> override.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexDirectoryViewHookTests : FileIndexDirectoryViewTestBase
{
    [TestCleanup]
    public void ResetJournalSettings() => UsnJournalSettingsQuery.Dependencies.ResetToDefaults();

    [TestMethod]
    public async Task QueryUsnJournalSettings_ServesADirectoryView()
    {
        var expected = new UsnJournalSettings { MaximumSize = 64L * 1024 * 1024, AllocationDelta = 8L * 1024 * 1024 };
        UsnJournalSettingsQuery.Dependencies._queryOverride =
            volume => volume == 'T' ? expected : throw new IOException($"Unexpected volume {volume}");
        await using var index = await OpenViewAsync();

        var settings = index.ReadUsnJournalSettings();

        Assert.AreEqual(expected.MaximumSize, settings.MaximumSize);
        Assert.AreEqual(expected.AllocationDelta, settings.AllocationDelta);
    }
}
