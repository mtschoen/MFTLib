using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The producer cases whose subject is the real file system: the attributes, times, reparse points and hidden entries
///     its enumeration reports, and its own inventory of a generated tree. The rest of the producer's behavior runs over
///     an in-memory tree in <see cref="EnumerationProducerTests" />.
/// </summary>
[TestClass]
public sealed class EnumerationProducerRealFileSystemTests : EnumerationProducerTestBase
{
    protected override bool UsesMemoryTree => false;

    [TestMethod]
    public async Task Produce_RootRowCarriesTheRootDirectoriesRealLastWriteTimeAndAttributes()
    {
        var rootMoment = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(_treeRoot, rootMoment);
        var snapshot = Produce(out var block);
        try
        {
            ref readonly var root = ref block.Rows[0];
            Assert.IsTrue(root.LastWriteTimeKnown);
            Assert.AreEqual(rootMoment, root.ModifiedUtc, "The root row must not be stamped with the scan clock.");
            Assert.AreEqual((uint)(new DirectoryInfo(_treeRoot).Attributes | FileAttributes.Directory), root.Attributes);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_DirectorySymbolicLink_RecordsRowButDoesNotFollowIt()
    {
        var linkPath = Path.Combine(_treeRoot, "RootLink");
        Exception? linkFailure = null;
        try
        {
            Directory.CreateSymbolicLink(linkPath, _treeRoot);
        }
        catch (Exception exception)
        {
            linkFailure = exception;
        }
        if (linkFailure is not null)
        {
            Assert.Inconclusive($"Could not create a directory symbolic link: {linkFailure.Message}");
        }

        var snapshot = Produce(out var block);
        try
        {
            // Root, Documents, Projects, Pictures, readme.md, report.pdf, holiday.jpg, RootLink.
            Assert.AreEqual(8u, block.Header.RowCount);
            Assert.IsFalse(block.Header.IsCapacityExhausted);

            var link = EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, "RootLink"));
            Assert.IsTrue(link.HasValue);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_IndexesHiddenAndSystemEntries()
    {
        // Hidden on Windows is an attribute bit; on Linux and macOS it is a leading-dot naming
        // convention. Giving the file both makes the assertion meaningful on every platform.
        const string hiddenName = ".hidden.txt";
        var hiddenPath = Path.Combine(_treeRoot, hiddenName);
        AddFile(hiddenPath, 6);
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hiddenPath, File.GetAttributes(hiddenPath) | FileAttributes.Hidden);
        }

        var snapshot = Produce(out _);
        try
        {
            var entry = EnumerationLookupTestAccess.FindByPath(snapshot, Path.Combine(_treeRoot, hiddenName));
            Assert.IsTrue(entry.HasValue);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task Produce_ParallelAndSequentialHaveEquivalentGeneratedTreeContent()
    {
        EnumerationWalkTestSupport.GenerateBranchingTree(_treeRoot, 4, 3, 3);
        AddFile(Path.Combine(_treeRoot, ((char)0xE9).ToString() + new string('n', 253)));
        const int fixedYear = 2026;
        const int fixedHour = 12;
        var fixedTime = new DateTime(fixedYear, 1, 1, fixedHour, 0, 0, DateTimeKind.Utc);
        foreach (var dir in Directory.EnumerateDirectories(_treeRoot, "*", SearchOption.AllDirectories))
        {
            Directory.SetLastWriteTimeUtc(dir, fixedTime);
        }
        foreach (var file in Directory.EnumerateFiles(_treeRoot, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, fixedTime);
        }
        var expected = EnumerationWalkTestSupport.FileSystemInventory(_treeRoot).ToHashSet();
        var sequential = Produce(out var firstBlock, maximumWorkers: 1);
        try
        {
            var parallel = Produce(out var secondBlock, maximumWorkers: 2);
            try
            {
                Assert.IsFalse(firstBlock.Header.IsCapacityExhausted);
                Assert.IsFalse(secondBlock.Header.IsCapacityExhausted);
                Assert.AreEqual(firstBlock.Header.AccessDeniedSubtreeCount, secondBlock.Header.AccessDeniedSubtreeCount);
                Assert.IsTrue(EnumerationWalkTestSupport.Inventory(sequential[0])
                    .SetEquals(EnumerationWalkTestSupport.Inventory(parallel[0])));
                Assert.IsTrue(expected.SetEquals(EnumerationWalkTestSupport.Inventory(sequential[0])));
                Assert.IsTrue(expected.SetEquals(EnumerationWalkTestSupport.Inventory(parallel[0])));
            }
            finally
            {
                await parallel.ReleaseNowAsync();
            }
        }
        finally
        {
            await sequential.ReleaseNowAsync();
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public void DirectoryRead_CancellationAfterOneEntryThrowsOperationCanceledException(int entryCount)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        Action cancel = cancellation.Cancel;
        var directory = Path.Combine(_treeRoot, "cancellation");
        AddDirectory(directory);
        for (var entry = 0; entry < entryCount; entry++)
        {
            AddFile(Path.Combine(directory, $"entry-{entry}"), 7);
        }
        var options = new EnumerationProducerOptions { DirectorySource = Source, RootDirectory = directory, Root = new VolumeKey('T') };
        var reader = new EnumerationDirectoryReader(options)
        {
            BeforeMoveNext = (_, observed) =>
            {
                if (observed == Math.Min(entryCount, 1))
                {
                    cancel();
                }
            }
        };
        var thrown = Assert.ThrowsExactly<OperationCanceledException>(
            () => reader.Read(new EnumerationDirectoryWork(directory, 0), token));
        Assert.AreEqual(token, thrown.CancellationToken);
    }

    [TestMethod]
    public void EstimateRowCount_IsAtLeastTheMinimumAndDoesNotThrowOnAMissingDirectory()
    {
        Assert.IsGreaterThan(0u, EnumerationProducer.EstimateRowCount(_treeRoot, FileSystemDirectorySource.Instance));
        Assert.IsGreaterThan(0u, EnumerationProducer.EstimateRowCount(Path.Combine(_treeRoot, "nope"), FileSystemDirectorySource.Instance));
    }

    [TestMethod]
    public async Task Produce_HiddenAttribute_PrunesHiddenDirectories()
    {
        // Hidden is an attribute bit on Windows and the dot-name convention elsewhere, which .NET reports as Hidden.
        var hidden = TreePath(".cache");
        AddDirectory(hidden);
        AddFile(Path.Combine(hidden, "blob.bin"));
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        }

        await AssertProduced(new DirectoryWalkOptions { PrunedDirectoryAttributes = FileAttributes.Hidden },
            present: [hidden, TreePath("Documents", "readme.md")],
            absent: [Path.Combine(hidden, "blob.bin")]);
    }

    [TestMethod]
    public async Task Produce_WithoutRules_EntersHiddenAndDotDirectories()
    {
        var gitDirectory = TreePath(".git");
        AddDirectory(gitDirectory);
        AddFile(Path.Combine(gitDirectory, "HEAD"), 20);
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(gitDirectory, File.GetAttributes(gitDirectory) | FileAttributes.Hidden);
        }

        await AssertProduced(new DirectoryWalkOptions(), present: [Path.Combine(gitDirectory, "HEAD")], absent: []);
    }
}
