using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     Entries and roots whose last write time cannot be read are marked unknown and stay indexed.
/// </summary>
public sealed partial class EnumerationProducerTests
{
    [TestMethod]
    public async Task Produce_UnknownLastWriteTimeEntries_MarksUnknownAndIndexesSiblingsAndQueryFiltersExcludeThem()
    {
        var healthyTime = new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var childTime = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        var badFile = TreePath("unknown-time.txt");
        var badDir = TreePath("unknown-dir");
        var childInBadDir = TreePath("unknown-dir", "inside.txt");
        var healthySibling = TreePath("healthy.txt");

        MemoryTree.AddFileWithUnknownLastWriteTime(badFile, length: 12);
        MemoryTree.AddDirectoryWithUnknownLastWriteTime(badDir);
        MemoryTree.AddFile(childInBadDir, length: 7, lastWriteTimeUtc: childTime);
        MemoryTree.AddFile(healthySibling, length: 9, lastWriteTimeUtc: healthyTime);

        foreach (var maximumWorkers in new[] { 1, 2 })
        {
            var snapshot = Produce(out var block, maximumWorkers: maximumWorkers);
            try
            {
                Assert.AreEqual(0u, block.Header.AccessDeniedSubtreeCount);
                Assert.IsFalse(block.Header.IsCapacityExhausted);
                // 7 baseline rows + badFile + badDir + childInBadDir + healthySibling = 11.
                Assert.AreEqual(11u, block.Header.RowCount);
                Assert.AreEqual(11u, block.Header.LiveRowCount);

                var badFileEntry = EnumerationLookupTestAccess.FindByPath(snapshot, badFile);
                Assert.IsTrue(badFileEntry.HasValue);
                var badFileVal = badFileEntry.GetValueOrDefault();
                Assert.IsFalse(badFileVal.IsLastWriteTimeKnown);
                Assert.AreEqual(DateTime.MinValue, badFileVal.LastWriteTime);
                Assert.AreEqual(12L, badFileVal.Size);
                ref readonly var badFileRow = ref block.Rows[(int)badFileVal.RowIndex];
                Assert.AreNotEqual(RowFlags.None, badFileRow.Flags & RowFlags.LastWriteTimeUnknown);
                Assert.AreEqual(0L, badFileRow.ModifiedTicks);

                var badDirEntry = EnumerationLookupTestAccess.FindByPath(snapshot, badDir);
                Assert.IsTrue(badDirEntry.HasValue);
                var badDirVal = badDirEntry.GetValueOrDefault();
                Assert.IsTrue(badDirVal.IsDirectory);
                Assert.IsFalse(badDirVal.IsLastWriteTimeKnown);
                Assert.AreEqual(DateTime.MinValue, badDirVal.LastWriteTime);
                ref readonly var badDirRow = ref block.Rows[(int)badDirVal.RowIndex];
                Assert.AreNotEqual(RowFlags.None, badDirRow.Flags & RowFlags.LastWriteTimeUnknown);
                Assert.AreEqual(0L, badDirRow.ModifiedTicks);

                var siblingEntry = EnumerationLookupTestAccess.FindByPath(snapshot, healthySibling);
                Assert.IsTrue(siblingEntry.HasValue);
                var siblingVal = siblingEntry.GetValueOrDefault();
                Assert.IsTrue(siblingVal.IsLastWriteTimeKnown);
                Assert.AreEqual(healthyTime, siblingVal.LastWriteTime);

                var childEntry = EnumerationLookupTestAccess.FindByPath(snapshot, childInBadDir);
                Assert.IsTrue(childEntry.HasValue);
                var childVal = childEntry.GetValueOrDefault();
                Assert.IsTrue(childVal.IsLastWriteTimeKnown);
                Assert.AreEqual(childTime, childVal.LastWriteTime);
            }
            finally
            {
                await snapshot.ReleaseNowAsync();
            }
        }

        await using var index = await FileIndex.OpenAsync(
            Fixture.Options(producer: ProducerSelection.WalkOnly), TestContext.CancellationToken);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(11u, index.Status.Block!.LiveRowCount);

        var allNames = index.Search(new SearchQuery(namePattern: null), TestContext.CancellationToken).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.AreEqual(11, allNames.Count);
        Assert.Contains("unknown-time.txt", allNames);
        Assert.Contains("unknown-dir", allNames);
        Assert.Contains("inside.txt", allNames);
        Assert.Contains("healthy.txt", allNames);

        var minFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMinimum = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("unknown-time.txt", minFiltered);
        Assert.DoesNotContain("unknown-dir", minFiltered);
        Assert.Contains("inside.txt", minFiltered);
        Assert.Contains("healthy.txt", minFiltered);

        var maxFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMaximum = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("unknown-time.txt", maxFiltered);
        Assert.DoesNotContain("unknown-dir", maxFiltered);
        Assert.Contains("inside.txt", maxFiltered);
        Assert.Contains("healthy.txt", maxFiltered);
    }

    [TestMethod]
    public async Task OpenAsync_RootDirectoryWithUnknownLastWriteTime_SettlesReadyAndMarksRowZeroUnknown()
    {
        var healthyTime = new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var badRoot = TreePath("unknown-root");
        var childFile = Path.Combine(badRoot, "child.txt");

        MemoryTree.AddDirectoryWithUnknownLastWriteTime(badRoot, FileAttributes.Hidden);
        MemoryTree.AddFile(childFile, length: 17, lastWriteTimeUtc: healthyTime);

        Assert.IsTrue(MemoryTree.TryReadDirectory(badRoot, out var attributes, out var lastWriteTimeUtc));
        Assert.AreEqual(FileAttributes.Hidden | FileAttributes.Directory, attributes);
        Assert.IsNull(lastWriteTimeUtc);
        Assert.IsTrue(ResolvedRoot.Exists(MemoryTree, badRoot));

        var options = new FileIndexOptions
        {
            Root = RootKey.FromDirectory(badRoot),
            Producer = ProducerSelection.WalkOnly,
            DirectorySource = MemoryTree,
            FinalPath = path => new FinalPathResolution(path, null),
            CacheMode = CacheMode.Disabled,
            BlockStore = MemoryBlockDirectory.Anonymous
        };
        var resolved = RootResolution.Resolve(RootKind.PrepareOpenOptions(options));
        Assert.IsTrue(resolved.IsPresent);

        await using var index = await FileIndex.OpenAsync(options, TestContext.CancellationToken);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(2u, index.Status.Block!.LiveRowCount);

        var block = index.CurrentBlock!.Block;
        ref readonly var rootRow = ref block.Rows[0];
        Assert.AreNotEqual(RowFlags.None, rootRow.Flags & RowFlags.LastWriteTimeUnknown);
        Assert.IsFalse(rootRow.LastWriteTimeKnown);
        Assert.AreEqual(0L, rootRow.ModifiedTicks);
        Assert.AreEqual(DateTime.MinValue, rootRow.ModifiedUtc);
        Assert.AreEqual((uint)(FileAttributes.Hidden | FileAttributes.Directory), rootRow.Attributes);

        var all = index.Search(new SearchQuery(namePattern: null), TestContext.CancellationToken).ToArray();
        Assert.HasCount(2, all);
        var rootEntry = all.Single(entry => entry.IsDirectory);
        Assert.IsFalse(rootEntry.IsLastWriteTimeKnown);
        Assert.AreEqual(DateTime.MinValue, rootEntry.LastWriteTime);
        var childEntry = all.Single(entry => !entry.IsDirectory);
        Assert.AreEqual("child.txt", childEntry.Name);
        Assert.IsTrue(childEntry.IsLastWriteTimeKnown);
        Assert.AreEqual(healthyTime, childEntry.LastWriteTime);
        Assert.AreEqual(17L, childEntry.Size);

        var minFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMinimum = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).ToArray();
        Assert.HasCount(1, minFiltered);
        Assert.AreEqual("child.txt", minFiltered[0].Name);

        var maxFiltered = index.Search(new SearchQuery(namePattern: null)
        {
            LastWriteTimeMaximum = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        }, TestContext.CancellationToken).ToArray();
        Assert.HasCount(1, maxFiltered);
        Assert.AreEqual("child.txt", maxFiltered[0].Name);
    }
}
