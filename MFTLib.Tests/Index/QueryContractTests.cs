using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class QueryContractTests
{
    [TestMethod]
    public void SearchQuery_DefaultsMatchThePublishedContract()
    {
        var query = new SearchQuery("report");

        Assert.AreEqual("report", query.NamePattern);
        Assert.IsFalse(query.CaseSensitive);
        Assert.IsNull(query.Subtree);
        Assert.IsNull(query.IsDirectory);
        Assert.IsNull(query.SizeMinimum);
        Assert.IsNull(query.SizeMaximum);
        Assert.IsNull(query.LastWriteTimeMinimum);
        Assert.IsNull(query.LastWriteTimeMaximum);
    }

    [TestMethod]
    public void RootStatus_DefaultsMatchThePublishedContract()
    {
        var status = SyntheticNotifications.CreateRootStatus(new VolumeKey('T'), RootState.Ready,
            SyntheticNotifications.CreateRootBlockStatus(BlockOrigin.ProducedByScan, 40, false,
                new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc)), null);

        Assert.AreEqual(0u, status.Block!.AccessDeniedSubtreeCount);
        Assert.IsNull(status.Watch.FailureMessage);
        Assert.IsNull(status.Failure);
    }

    [TestMethod]
    public void FileChange_CarriesThePreviousPathOnlyForRenames()
    {
        var moment = new DateTime(2026, 9, 17, 12, 0, 0, DateTimeKind.Utc);
        var created = new FileChange(FileChangeKind.Created, default, new ChangeSite("T:\\", "T:\\"), moment);
        var renamed = new FileChange(FileChangeKind.Renamed, default, new ChangeSite("T:\\renamed.txt", "renamed.txt"), moment,
            "T:\\before.txt");

        Assert.IsNull(created.PreviousPath);
        Assert.AreEqual("T:\\before.txt", renamed.PreviousPath);
        Assert.AreEqual(FileChangeKind.Renamed, renamed.Kind);
        Assert.AreEqual(moment, created.Timestamp);
        Assert.AreEqual(moment, renamed.Timestamp);
    }
}
