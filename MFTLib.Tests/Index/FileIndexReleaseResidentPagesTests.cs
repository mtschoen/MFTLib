using System.Diagnostics;
using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed partial class FileIndexReleaseResidentPagesTests : IndexTreeTestBase, IAsyncDisposable
{
    protected override bool UsesMemoryTree => true;

    // The tree is read-only for every test, so it is built once per class; only the index (which the tests
    // dispose, release and trim) and its cache directory are per-test.
    static readonly MemoryDirectoryTree SharedTree = BuildSharedTree();

    FileIndex? _index;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    static MemoryDirectoryTree BuildSharedTree()
    {
        var tree = new MemoryDirectoryTree(Path.Join(Path.GetTempPath(), $"mftlib-memory-tree-{Guid.NewGuid():N}"));
        tree.AddFile(Path.Combine(tree.RootPath, "Documents", "readme.md"), length: 5);
        for (var directory = 0; directory < 20; directory++)
        {
            for (var file = 0; file < 20; file++)
            {
                tree.AddFile(Path.Combine(tree.RootPath, $"d{directory}", $"f{file}.txt"), length: 1);
            }
        }

        return tree;
    }

    [TestInitialize]
    public async Task Initialize()
    {
        var options = SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = new VolumeKey('T'),
            Producer = ProducerSelection.WalkOnly,
            CacheDirectory = CacheDirectoryPath,
            BlockStore = CacheStore,
            DirectorySource = SharedTree
        }, 0x0BADF00D, volume: new VolumeKey('T'), volumeRootDirectory: SharedTree.RootPath);
        _index = await FileIndex.OpenAsync(options, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_index is not null)
            {
                await _index.DisposeAsync();
            }
        }
        finally
        {
            Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WorkingSetExInformation
    {
        public nuint VirtualAddress;
        public nuint VirtualAttributes;
    }

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryWorkingSetEx(nint process, WorkingSetExInformation* information, int bytes);

    // One batched query for every page: a single call keeps the window in which the operating system can trim
    // the working set as short as possible, and the returned flags are one consistent snapshot.
    static unsafe int ResidentPages(byte* start, int pageCount)
    {
        var information = new WorkingSetExInformation[pageCount];
        for (var page = 0; page < pageCount; page++)
        {
            information[page].VirtualAddress = (nuint)(start + (long)page * Environment.SystemPageSize);
        }

        using var process = Process.GetCurrentProcess();
        fixed (WorkingSetExInformation* pointer = information)
        {
            Assert.IsTrue(QueryWorkingSetEx(process.Handle, pointer, pageCount * Marshal.SizeOf<WorkingSetExInformation>()));
        }

        return information.Count(entry => (entry.VirtualAttributes & 1) != 0);
    }

    [TestMethod]
    public void ReleaseResidentPages_TrimsTheBlockOnceAndKeepsResults()
    {
        var block = _index!.CurrentBlock!.Block;
        var ranges = new List<(long Start, long End)>();
        block.Hooks._trimViewRange = (start, end) =>
        {
            ranges.Add((start, end));
            return 0;
        };
        var query = new SearchQuery("f1*", NameMatchMode.Glob);
        var before = _index.Search(query, TestContext.CancellationToken).Select(entry => entry.Path).Order().ToArray();

        Assert.IsTrue(_index.ReleaseResidentPages());

        var pageBytes = (long)Environment.SystemPageSize;
        Assert.AreSequenceEqual([(0L, block.Length / pageBytes * pageBytes)], ranges);
        Assert.AreSequenceEqual(before,
            _index.Search(query, TestContext.CancellationToken).Select(entry => entry.Path).Order().ToArray());
    }

    [TestMethod]
    public void ReleaseResidentPages_DisposedIndex_Throws()
    {
        _index!.DisposeAsync().AsTask().GetAwaiter().GetResult();

        Assert.ThrowsExactly<ObjectDisposedException>(() => _index.ReleaseResidentPages());
    }

    [TestMethod]
    public async Task ReleaseResidentPages_ReleasedBlock_DoesNotTrim()
    {
        var rootBlock = _index!.CurrentBlock!;
        var calls = 0;
        rootBlock.Block.Hooks._trimViewRange = (_, _) => ++calls;
        await rootBlock.ReleaseNowAsync();

        Assert.IsFalse(_index.ReleaseResidentPages());
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public void ReleaseResidentPages_ConcurrentWithReaders_ResultsStayIdentical()
    {
        var query = new SearchQuery("f1*", NameMatchMode.Glob);
        var expected = _index!.Search(query, TestContext.CancellationToken).Select(entry => entry.Path).Order().ToArray();
        var failures = new List<string>();

        Parallel.For(0, 8, worker =>
        {
            for (var iteration = 0; iteration < 25; iteration++)
            {
                if (worker % 2 == 0)
                {
                    _ = _index.ReleaseResidentPages();
                    continue;
                }

                var paths = _index.Search(query, TestContext.CancellationToken).Select(entry => entry.Path).Order().ToArray();
                if (!paths.SequenceEqual(expected))
                {
                    lock (failures)
                    {
                        failures.Add($"{paths.Length} results, expected {expected.Length}");
                    }
                }
            }
        });

        Assert.IsEmpty(failures);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public unsafe void ReleaseResidentPages_RemovesTheViewFromTheWorkingSet()
    {
        var block = _index!.CurrentBlock!.Block;
        var pageCount = (int)(block.Length / Environment.SystemPageSize);
        fixed (FileRow* first = block.Rows)
        {
            var start = (byte*)first - BlockLayout.RowRegionOffset;
            long checksum = 0;
            for (var page = 0; page < pageCount; page++)
            {
                checksum += start[(long)page * Environment.SystemPageSize];
            }

            if (ResidentPages(start, pageCount) == 0)
            {
                Assert.Inconclusive("The operating system trimmed every page before the release; nothing to compare.");
            }

            Assert.IsTrue(_index.ReleaseResidentPages());

            Assert.AreEqual(0, ResidentPages(start, pageCount),
                "Every page in the view must have left the working set.");
            Assert.AreEqual(checksum, Enumerable.Range(0, pageCount).Sum(page => (long)start[(long)page * Environment.SystemPageSize]),
                "The mapping stays valid and refaults the same bytes.");
        }
    }
}
