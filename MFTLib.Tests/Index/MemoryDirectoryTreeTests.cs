using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The in-memory directory source and the walk reading through it: entries, faults and the walk's own pruning,
///     with no directory on the disk. <see cref="Read_ServesTheSameEntriesAsTheFileSystem" /> alone builds a real tree,
///     because its subject is that the two sources agree.
/// </summary>
[TestClass]
public sealed class MemoryDirectoryTreeTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    public TestContext TestContext { get; set; } = null!;

    EnumerationDirectoryReader Reader(DirectoryWalkOptions? walk = null) =>
        new(new EnumerationProducerOptions
        {
            RootDirectory = TreeRoot,
            Root = new VolumeKey('T'),
            DirectoryWalk = DirectoryWalkOptions.Admit(walk ?? new DirectoryWalkOptions()),
            DirectorySource = MemoryTree
        });

    string InTree(string name) => Path.Combine(TreeRoot, name);

    [TestMethod]
    public void Read_BuffersEveryEntryOfTheDirectoryWithItsMetadata()
    {
        var moment = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        MemoryTree.AddFile(InTree("big.bin"), length: 123, lastWriteTimeUtc: moment);
        MemoryTree.AddDirectory(InTree("Pictures"));

        var result = Reader().Read(new EnumerationDirectoryWork(TreeRoot, 7), CancellationToken.None);

        var entries = result.Entries.ToDictionary(entry => result.Name(entry).ToString());
        Assert.AreEqual(3, entries.Count);
        var big = entries["big.bin"];
        Assert.AreEqual(123L, big.Columns.Size);
        Assert.AreEqual(moment.Ticks, big.Columns.ModifiedTicks);
        Assert.AreEqual(7u, big.Columns.ParentRow);
        Assert.IsFalse(big.CanDescend);
        Assert.IsTrue(entries["Pictures"].CanDescend);
        Assert.IsTrue(entries["Documents"].CanDescend);
        Assert.IsFalse(result.SubtreeSkipped);
    }

    [TestMethod]
    public void Read_ADirectoryTheTreeDoesNotHoldSkipsItsSubtree()
    {
        var result = Reader().Read(new EnumerationDirectoryWork(InTree("absent"), 0), CancellationToken.None);

        Assert.IsTrue(result.SubtreeSkipped);
        Assert.IsEmpty(result.Entries);
    }

    [TestMethod]
    [DataRow("unauthorized")]
    [DataRow("io")]
    public void Read_AScriptedFaultSkipsTheSubtree(string kind)
    {
        MemoryTree.FailRead(InTree("Documents"), kind == "io"
            ? new IOException("scripted")
            : new UnauthorizedAccessException("scripted"));

        var result = Reader().Read(new EnumerationDirectoryWork(InTree("Documents"), 0), CancellationToken.None);

        Assert.IsTrue(result.SubtreeSkipped);
    }

    [TestMethod]
    public void Read_ReportsTheObservedCountBeforeEachAdvance()
    {
        var observations = new List<int>();
        var reader = Reader();
        reader.BeforeMoveNext = (_, observed) => observations.Add(observed);
        MemoryTree.AddFile(InTree("second.md"));

        reader.Read(new EnumerationDirectoryWork(TreeRoot, 0), CancellationToken.None);

        Assert.AreSequenceEqual([0, 1, 2], observations);
    }

    [TestMethod]
    public void Read_ACancelledTokenThrowsBeforeTheDirectoryIsRead()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.ThrowsExactly<OperationCanceledException>(() =>
            Reader().Read(new EnumerationDirectoryWork(TreeRoot, 0), cancellation.Token));
    }

    [TestMethod]
    public void Read_WalkOptionsStillPruneByNamePatternAttributeAndReparsePoint()
    {
        MemoryTree.AddDirectory(InTree("node_modules"));
        MemoryTree.AddDirectory(InTree("cache-1"));
        MemoryTree.AddDirectory(InTree("junction"), FileAttributes.ReparsePoint);
        MemoryTree.AddDirectory(InTree("offline"), FileAttributes.Offline);
        MemoryTree.AddDirectory(InTree(".hidden"));

        var walk = new DirectoryWalkOptions
        {
            PrunedDirectoryNames = ["node_modules"],
            PrunedDirectoryNamePatterns = [new System.Text.RegularExpressions.Regex("^cache-")],
            PrunedDirectoryAttributes = FileAttributes.Offline,
            PruneDotDirectories = true
        };
        var result = Reader(walk).Read(new EnumerationDirectoryWork(TreeRoot, 0), CancellationToken.None);

        var descended = result.Entries.Where(entry => entry.CanDescend)
            .Select(entry => result.Name(entry).ToString()).ToArray();
        Assert.AreSequenceEqual(["Documents"], descended);
        Assert.HasCount(6, result.Entries);
    }

    [TestMethod]
    public void Read_APrunedPathIsRecordedButNotEntered()
    {
        MemoryTree.AddDirectory(InTree("Skipped"));

        var walk = new DirectoryWalkOptions { PrunedDirectoryPaths = [InTree("Skipped")] };
        var result = Reader(walk).Read(new EnumerationDirectoryWork(TreeRoot, 0), CancellationToken.None);

        var descended = result.Entries.Where(entry => entry.CanDescend)
            .Select(entry => result.Name(entry).ToString()).ToArray();
        Assert.AreSequenceEqual(["Documents"], descended);
        Assert.HasCount(2, result.Entries);
    }

    [TestMethod]
    public async Task Produce_WalksTheWholeMemoryTreeIntoABlock()
    {
        MemoryTree.AddFile(InTree(Path.Combine("Documents", "Projects", "report.pdf")), length: 100);
        MemoryTree.AddFile(InTree(Path.Combine("Pictures", "holiday.jpg")), length: 50);
        var producer = new EnumerationProducer(new EnumerationProducerOptions
        {
            RootDirectory = TreeRoot,
            Root = new VolumeKey('T'),
            DirectorySource = MemoryTree
        });
        CacheStore.PrepareDirectory(CacheDirectoryPath);
        // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the snapshot released below
        var block = TestBlocks.Create(Path.Combine(CacheDirectoryPath, "T-00000001.mlix"), store: CacheStore,
            slotCapacity: 4096, namePoolCapacity: 1048576, volumeSerial: 1);
        var writer = new BlockWriter(block);
        using var lease = await EnumerationWalkLimit.EnterAsync(CancellationToken.None);

        producer.Produce(writer, progress: null, lease, CancellationToken.None);
        writer.Complete(new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc), null, cancellationToken: TestContext.CancellationToken);

        RootBlock[] snapshot = [new RootBlock(new VolumeKey('T'), block, rootDirectoryPath: TreeRoot)];
        try
        {
            // Root, Documents, readme.md, Projects, report.pdf, Pictures, holiday.jpg.
            Assert.AreEqual(7u, block.Header.RowCount);
            Assert.AreEqual(0u, block.Header.AccessDeniedSubtreeCount);
            var report = EnumerationLookupTestAccess.FindByPath(snapshot,
                Path.Combine(TreeRoot, "Documents", "Projects", "report.pdf"));
            Assert.AreEqual(100L, report.GetValueOrDefault().Size);
        }
        finally
        {
            await snapshot.ReleaseNowAsync();
        }
    }

    [TestMethod]
    public void EstimateRowCount_CountsTheRootsEntriesAndDirectoriesFromTheSource()
    {
        // TreeRoot starts with 1 directory (Documents); add 79 directories and 20 files for 100 entries, 80 directories.
        for (var i = 0; i < 79; i++)
        {
            MemoryTree.AddDirectory(InTree($"dir-{i:D2}"));
        }

        for (var i = 0; i < 20; i++)
        {
            MemoryTree.AddFile(InTree($"file-{i:D2}.txt"));
        }

        Assert.AreEqual(8100u, EnumerationProducer.EstimateRowCount(TreeRoot, MemoryTree));
        Assert.AreEqual(4096u, EnumerationProducer.EstimateRowCount(InTree("absent"), MemoryTree));
    }

    [TestMethod]
    public void Remove_DropsTheEntryAndEverythingUnderIt()
    {
        Assert.IsTrue(MemoryTree.Remove(InTree("Documents")));
        Assert.IsFalse(MemoryTree.Remove(InTree("Documents")));

        var result = Reader().Read(new EnumerationDirectoryWork(TreeRoot, 0), CancellationToken.None);
        Assert.IsEmpty(result.Entries);
    }

    [TestMethod]
    public void AddFile_BeneathAFileIsRejected()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            MemoryTree.AddFile(InTree(Path.Combine("Documents", "readme.md", "inside"))));
    }

    [TestMethod]
    public void AddDirectory_RejectsPathsOutsideTheRoot()
    {
        var parent = Path.GetDirectoryName(TreeRoot)!;
        Assert.ThrowsExactly<ArgumentException>(() => MemoryTree.AddDirectory(parent));
        Assert.ThrowsExactly<ArgumentException>(() => MemoryTree.AddDirectory(Path.Combine(parent, "sibling")));
        if (OperatingSystem.IsWindows())
        {
            var otherDrive = char.ToUpperInvariant(TreeRoot[0]) == 'Z' ? @"Y:\other" : @"Z:\other";
            Assert.ThrowsExactly<ArgumentException>(() => MemoryTree.AddDirectory(otherDrive));
        }
    }

    [TestMethod]
    public void ReadingAPathOutsideTheRoot_FindsNoDirectoryAsTheFileSystemDoes()
    {
        var sibling = Path.Combine(Path.GetDirectoryName(TreeRoot)!, "sibling");

        Assert.IsFalse(MemoryTree.TryReadDirectory(sibling, out _, out _));
        Assert.IsFalse(MemoryTree.TryReadDirectory(Path.GetDirectoryName(TreeRoot)!, out _, out _));
        Assert.IsTrue(Reader().Read(new EnumerationDirectoryWork(sibling, 0), CancellationToken.None).SubtreeSkipped);
    }

    [TestMethod]
    public void Read_ServesTheSameEntriesAsTheFileSystem()
    {
        // A real tree on purpose: the point is that the memory source and the file system agree on one tree.
        using var real = new TempDirectory("mftlib-parity");
        Directory.CreateDirectory(Path.Combine(real.Path, "Documents"));
        File.WriteAllText(Path.Combine(real.Path, "Documents", "readme.md"), "hello");
        File.WriteAllText(Path.Combine(real.Path, "big.bin"), new string('x', 321));
        Directory.CreateDirectory(Path.Combine(real.Path, "Pictures"));
        Directory.CreateDirectory(Path.Combine(real.Path, "..retained"));
        var memory = new MemoryDirectoryTree(real.Path + "-memory");
        memory.AddFile(Path.Combine(memory.RootPath, "Documents", "readme.md"), length: 5);
        memory.AddFile(Path.Combine(memory.RootPath, "big.bin"), length: 321);
        memory.AddDirectory(Path.Combine(memory.RootPath, "Pictures"));
        memory.AddDirectory(Path.Combine(memory.RootPath, "..retained"));

        string[] Describe(IDirectorySource source, string root)
        {
            var reader = new EnumerationDirectoryReader(new EnumerationProducerOptions
            {
                RootDirectory = root,
                Root = new VolumeKey('T'),
                DirectorySource = source
            });
            var result = reader.Read(new EnumerationDirectoryWork(root, 0), CancellationToken.None);
            return [.. result.Entries.Select(entry =>
                    $"{result.Name(entry)}|{entry.Columns.Flags}|{entry.Columns.Size}|{entry.CanDescend}")
                .OrderBy(line => line, StringComparer.Ordinal)];
        }

        Assert.AreSequenceEqual(Describe(FileSystemDirectorySource.Instance, real.Path), Describe(memory, memory.RootPath));
    }
}
