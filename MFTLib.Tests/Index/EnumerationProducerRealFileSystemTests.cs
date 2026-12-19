using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>
///     The producer cases whose subject is the real file system: the attributes, times, reparse points and hidden entries
///     its enumeration reports, and its own inventory of a generated tree. The rest of the producer's behavior runs over
///     an in-memory tree in <see cref="EnumerationProducerTests" />.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed partial class EnumerationProducerRealFileSystemTests : EnumerationProducerTestBase
{
    protected override bool UsesMemoryTree => false;

    [TestCleanup]
    public void ResetEntryReadHook() => FileSystemDirectorySource.Hooks.ResetToDefaults();

    [TestMethod]
    public void DirectoryRead_UnexpectedMetadataFailureIncludesEntryPathAndCause()
    {
        var directory = TreePath("Documents", "Projects");
        var entryPath = Path.Combine(directory, "report.pdf");
        var cause = new InvalidOperationException("Metadata unavailable.");
        FileSystemDirectorySource.Hooks._beforeEntryRead = (path, name) =>
        {
            if (path == directory && name.SequenceEqual("report.pdf"))
            {
                throw cause;
            }
        };
        var reader = new EnumerationDirectoryReader(new EnumerationProducerOptions
        {
            DirectorySource = Source,
            RootDirectory = directory,
            Root = RootKey.FromDirectory(directory)
        });

        var failure = Assert.ThrowsExactly<InvalidOperationException>(() =>
            reader.Read(new EnumerationDirectoryWork(directory, 0), TestContext.CancellationToken));

        Assert.Contains(entryPath, failure.Message);
        Assert.AreSame(cause, failure.InnerException);
    }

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

    [TestMethod]
    public async Task Produce_OutOfRangeWin32FileTime_MarksEntriesUnknownAndIndexesSiblings()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Win32 out-of-range FILETIME test requires Windows.");
        }

        const long outOfRangeFileTime = 0x3000000000000000L;
        var healthyTime = new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var childTime = new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);

        var walkRoot = Path.Combine(_treeRoot, "invalid-filetime-walk");
        var badFile = Path.Combine(walkRoot, "bad-time.txt");
        var badDirectory = Path.Combine(walkRoot, "bad-dir");
        var childInBadDirectory = Path.Combine(badDirectory, "inside.txt");
        var healthySibling = Path.Combine(walkRoot, "healthy.txt");

        AddDirectory(badDirectory);
        AddFile(badFile, 12);
        AddFile(childInBadDirectory, 7);
        AddFile(healthySibling, 9);
        File.SetLastWriteTimeUtc(childInBadDirectory, childTime);
        File.SetLastWriteTimeUtc(healthySibling, healthyTime);
        SetRawLastWriteFileTime(badFile, outOfRangeFileTime);
        SetRawLastWriteFileTime(badDirectory, outOfRangeFileTime);

        Assert.IsGreaterThan(0u, EnumerationProducer.EstimateRowCount(walkRoot, FileSystemDirectorySource.Instance));

        var snapshot = Produce(out var block, rootDirectory: walkRoot);
        try
        {
            Assert.AreEqual(0u, block.Header.AccessDeniedSubtreeCount);
            Assert.IsFalse(block.Header.IsCapacityExhausted);
            // walkRoot, bad-time.txt, bad-dir, inside.txt, healthy.txt.
            Assert.AreEqual(5u, block.Header.RowCount);
            Assert.AreEqual(5u, block.Header.LiveRowCount);

            var badFileEntry = EnumerationLookupTestAccess.FindByPath(snapshot, badFile);
            Assert.IsTrue(badFileEntry.HasValue);
            var badFileVal = badFileEntry.GetValueOrDefault();
            Assert.IsFalse(badFileVal.IsLastWriteTimeKnown);
            Assert.AreEqual(DateTime.MinValue, badFileVal.LastWriteTime);
            Assert.AreEqual(12L, badFileVal.Size);
            ref readonly var badFileRow = ref block.Rows[(int)badFileVal.RowIndex];
            Assert.AreNotEqual(RowFlags.None, badFileRow.Flags & RowFlags.LastWriteTimeUnknown);
            Assert.AreEqual(0L, badFileRow.ModifiedTicks);

            var badDirEntry = EnumerationLookupTestAccess.FindByPath(snapshot, badDirectory);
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
            Assert.AreEqual(9L, siblingVal.Size);

            var childEntry = EnumerationLookupTestAccess.FindByPath(snapshot, childInBadDirectory);
            Assert.IsTrue(childEntry.HasValue);
            var childVal = childEntry.GetValueOrDefault();
            Assert.IsTrue(childVal.IsLastWriteTimeKnown);
            Assert.AreEqual(childTime, childVal.LastWriteTime);
            Assert.AreEqual(7L, childVal.Size);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public async Task OpenAsync_RootDirectoryWithOutOfRangeWin32FileTime_SettlesReadyAndMarksRowZeroUnknown()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Win32 out-of-range FILETIME test requires Windows.");
        }

        const long outOfRangeFileTime = 0x3000000000000000L;
        var healthyTime = new DateTime(2025, 6, 2, 12, 0, 0, DateTimeKind.Utc);
        var badRoot = Path.Combine(_treeRoot, "invalid-root-filetime");
        var childFile = Path.Combine(badRoot, "healthy.txt");

        AddDirectory(badRoot);
        AddFile(childFile, 11);
        File.SetLastWriteTimeUtc(childFile, healthyTime);
        File.SetAttributes(badRoot, File.GetAttributes(badRoot) | FileAttributes.Hidden);
        SetRawLastWriteFileTime(badRoot, outOfRangeFileTime);

        const FileAttributes expectedRootAttributes = FileAttributes.Directory | FileAttributes.Hidden;
        Assert.IsTrue(FileSystemDirectorySource.Instance.TryReadDirectory(badRoot, out var attributes, out var lastWriteTimeUtc));
        Assert.IsNull(lastWriteTimeUtc);
        Assert.AreEqual(expectedRootAttributes, attributes & expectedRootAttributes);
        Assert.IsTrue(ResolvedRoot.Exists(null, badRoot));

        var options = new FileIndexOptions
        {
            Root = RootKey.FromDirectory(badRoot),
            Producer = ProducerSelection.WalkOnly,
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
        Assert.AreEqual(expectedRootAttributes, (FileAttributes)rootRow.Attributes & expectedRootAttributes);

        var all = index.Search(new SearchQuery(namePattern: null), TestContext.CancellationToken).ToArray();
        Assert.HasCount(2, all);
        var childEntry = all.Single(entry => !entry.IsDirectory);
        Assert.AreEqual("healthy.txt", childEntry.Name);
        Assert.IsTrue(childEntry.IsLastWriteTimeKnown);
        Assert.AreEqual(healthyTime, childEntry.LastWriteTime);
        Assert.AreEqual(11L, childEntry.Size);
    }

    static unsafe void SetRawLastWriteFileTime(string path, long fileTime)
    {
        const uint fileWriteAttributes = 0x0100u;
        const uint fileShareAll = 0x7u;
        const uint openExisting = 3u;
        const uint fileFlagBackupSemantics = 0x02000000u;

        using var handle = CreateFileW(path, fileWriteAttributes, fileShareAll, nint.Zero,
            openExisting, fileFlagBackupSemantics, nint.Zero);
        if (handle.IsInvalid)
        {
            Assert.Fail($"CreateFileW failed for '{path}' with Win32 error {Marshal.GetLastPInvokeError()}.");
        }

        if (!SetFileTime(handle, null, null, &fileTime))
        {
            Assert.Fail($"SetFileTime failed for '{path}' with Win32 error {Marshal.GetLastPInvokeError()}.");
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileTime(SafeFileHandle fileHandle, long* creationTime,
        long* lastAccessTime, long* lastWriteTime);
}
