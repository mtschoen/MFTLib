using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     A cache directory that cannot be created or secured is an operational fault, not a caller error: the open
///     settles as an owner lock that cannot be taken does, and nothing in the directory is read or written.
/// </summary>
[TestClass]
public sealed class FileIndexUnusableCacheDirectoryTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    protected override bool SeedDocuments => false;

    TempDirectory _scratch = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _scratch = new TempDirectory("mftlib-unusable-cache");
        MemoryTree.AddFile(Path.Combine(TreeRoot, "a.txt"), length: 1);
    }

    [TestCleanup]
    public void Cleanup() => _scratch.Dispose();

    FileIndexOptions Options(CacheMode mode, string cacheDirectory) =>
        Fixture.Options(volumeSerial: UniqueVolumeSerial, cacheMode: mode) with
        {
            BlockStore = FileBlockStore.Instance,
            CacheDirectory = cacheDirectory
        };

    /// <summary>A real path no directory can be made at, by the shape <paramref name="shape" /> names.</summary>
    string UnusablePath(string shape)
    {
        var file = Path.Combine(_scratch.Path, "occupied");
        File.WriteAllText(file, "keep");
        return shape switch
        {
            "file in the way" => file,
            "below a file" => Path.Combine(file, "cache"),
            "name too long" => Path.Combine(_scratch.Path, new string('n', 300)),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
    }

    [TestMethod]
    [DataRow("file in the way")]
    [DataRow("below a file")]
    [DataRow("name too long")]
    public async Task Persistent_ScansPrivately(string shape)
    {
        await using var index = await FileIndex.OpenAsync(
            Options(CacheMode.Persistent, UnusablePath(shape)), CancellationToken.None);

        AssertPrivateFallback(index.Status);
        Assert.AreEqual("keep", await File.ReadAllTextAsync(Path.Combine(_scratch.Path, "occupied"), TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow("file in the way")]
    [DataRow("below a file")]
    [DataRow("name too long")]
    public async Task ExistingOnly_FailsTheRootAndNamesTheDirectory(string shape)
    {
        var cacheDirectory = UnusablePath(shape);

        await using var index = await FileIndex.OpenAsync(
            Options(CacheMode.ExistingOnly, cacheDirectory), CancellationToken.None);

        AssertRefused(index.Status, cacheDirectory);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(CacheMode.Persistent)]
    [DataRow(CacheMode.ExistingOnly)]
    public async Task DriveThatDoesNotExist_SettlesTheRoot(CacheMode mode)
    {
        var used = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var letter = Enumerable.Range('A', 26).Select(value => (char)value).Last(value => !used.Contains(value));
        var cacheDirectory = $@"{letter}:\mftlib-cache";

        await using var index = await FileIndex.OpenAsync(Options(mode, cacheDirectory), CancellationToken.None);

        if (mode == CacheMode.Persistent)
        {
            AssertPrivateFallback(index.Status);
        }
        else
        {
            AssertRefused(index.Status, cacheDirectory);
        }
    }

    [TestMethod]
    [DataRow(CacheMode.Persistent, typeof(UnauthorizedAccessException))]
    [DataRow(CacheMode.ExistingOnly, typeof(UnauthorizedAccessException))]
    [DataRow(CacheMode.Persistent, typeof(IOException))]
    [DataRow(CacheMode.ExistingOnly, typeof(IOException))]
    [DataRow(CacheMode.Persistent, typeof(InvalidOperationException))]
    [DataRow(CacheMode.ExistingOnly, typeof(InvalidOperationException))]
    [DataRow(CacheMode.Persistent, typeof(NotSupportedException))]
    [DataRow(CacheMode.ExistingOnly, typeof(NotSupportedException))]
    public async Task DirectoryThatCannotBeSecured_IsNeitherLockedNorWritten(CacheMode mode, Type failureType)
    {
        var store = new FaultingBlockStore(FileBlockStore.Instance)
        {
            FailPrepareDirectory = _ => (Exception)Activator.CreateInstance(failureType, "access refused by the test")!,
            OwnerLockAttempted = path => Assert.Fail($"Locked '{path}' in an unsecured directory.")
        };
        var reports = new List<string>();
        var cacheDirectory = Path.Combine(_scratch.Path, "cache");
        Directory.CreateDirectory(cacheDirectory);
        var options = Options(mode, cacheDirectory) with { BlockStore = store, Diagnostics = reports.Add };

        await using var index = await FileIndex.OpenAsync(options, CancellationToken.None);

        if (mode == CacheMode.Persistent)
        {
            AssertPrivateFallback(index.Status);
        }
        else
        {
            AssertRefused(index.Status, "access refused by the test");
        }

        Assert.IsEmpty(Directory.EnumerateFileSystemEntries(cacheDirectory));
        Assert.IsTrue(reports.Exists(report => report.Contains("access refused by the test", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow(CacheMode.Persistent)]
    [DataRow(CacheMode.ExistingOnly)]
    public async Task RescanAfterTheDirectoryBecomesUsable_TakesTheCanonicalSlot(CacheMode mode)
    {
        var cacheDirectory = UnusablePath("file in the way");
        await using var index = await FileIndex.OpenAsync(Options(mode, cacheDirectory), CancellationToken.None);

        File.Delete(cacheDirectory);
        var result = await index.RescanAsync(CancellationToken.None);

        Assert.IsNull(result.Exception);
        Assert.AreEqual(RootState.Ready, index.Status.State);
        Assert.AreEqual(CacheLocation.OwnedCanonical, index.Status.Block!.CacheLocation);
    }

    [TestMethod]
    [DataRow(CacheMode.Persistent)]
    [DataRow(CacheMode.ExistingOnly)]
    public async Task RescanWhileTheDirectoryStaysUnusable_ScansPrivately(CacheMode mode)
    {
        var cacheDirectory = UnusablePath("file in the way");
        await using var index = await FileIndex.OpenAsync(Options(mode, cacheDirectory), CancellationToken.None);

        var result = await index.RescanAsync(CancellationToken.None);

        Assert.IsNull(result.Exception);
        AssertPrivateFallback(index.Status);
        Assert.AreEqual("keep", await File.ReadAllTextAsync(cacheDirectory, TestContext.CancellationToken));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(CacheMode.Persistent)]
    [DataRow(CacheMode.ExistingOnly)]
    public async Task DirectoryTooLongToBeAPath_IsAnArgumentError(CacheMode mode)
    {
        var options = Options(mode, Path.Combine(_scratch.Path, new string('n', 40_000)));

        var exception = await Assert.ThrowsExactlyAsync<ArgumentException>(
            () => FileIndex.OpenAsync(options, CancellationToken.None));

        Assert.AreEqual("options", exception.ParamName);
        Assert.IsInstanceOfType<PathTooLongException>(exception.InnerException);
    }

    [TestMethod]
    [DataRow(true, RootFailureKind.CacheDirectoryUnusable, "access refused by the test")]
    [DataRow(false, RootFailureKind.InUse, "in use by another FileIndex")]
    public async Task ExistingOnlyOpen_JoiningAPersistentSettleWithoutTheSlot_ReportsWhy(bool directoryUnusable,
        RootFailureKind expected, string expectedInMessage)
    {
        using var shared = new SharedScanFixture();
        var otherOwners = new List<IDisposable>();
        var cacheStore = shared.CacheStore;
        var store = new FaultingBlockStore(cacheStore);
        if (directoryUnusable)
        {
            store.FailPrepareDirectory = _ => new UnauthorizedAccessException("access refused by the test");
        }
        else
        {
            // Another owner takes the slot just before the index asks for it.
            store.OwnerLockAttempted = path =>
            {
                if (cacheStore.TryAcquireOwner(path) is { } owner)
                {
                    otherOwners.Add(owner);
                }
            };
        }

        var production = shared.HoldProduction();
        var writerOpening = FileIndex.OpenAsync(shared.Options(shared.Volume) with { BlockStore = store },
            TestContext.CancellationToken);
        try
        {
            await production.Entered;
            await using var cacheOnly = await FileIndex.OpenAsync(
                shared.Options(RootKey.FromDirectory(shared.SourcePath), CacheMode.ExistingOnly) with { BlockStore = store },
                TestContext.CancellationToken);

            Assert.AreEqual(expected, cacheOnly.Status.Failure?.Kind);
            StringAssert.Contains(cacheOnly.Status.Failure!.Message, expectedInMessage);
        }
        finally
        {
            production.Release();
            await (await writerOpening).DisposeAsync();
            otherOwners.ForEach(owner => owner.Dispose());
        }
    }

    [TestMethod]
    [DataRow(true, RootFailureKind.CacheDirectoryUnusable, "cannot be used")]
    [DataRow(false, RootFailureKind.InUse, "in use by another FileIndex")]
    public async Task ExistingOnlyOpen_AfterAPersistentPrivateScan_ReportsWhy(bool directoryUnusable,
        RootFailureKind expected, string expectedInMessage)
    {
        using var shared = new SharedScanFixture();
        var otherOwners = new List<IDisposable>();
        var occupied = UnusablePath("file in the way");
        var cacheStore = shared.CacheStore;
        var store = new FaultingBlockStore(cacheStore);
        if (!directoryUnusable)
        {
            // Another owner takes the slot just before the index asks for it.
            store.OwnerLockAttempted = path =>
            {
                if (cacheStore.TryAcquireOwner(path) is { } owner)
                {
                    otherOwners.Add(owner);
                }
            };
        }

        FileIndexOptions Shared(RootKey root, CacheMode? mode = null) => directoryUnusable
            ? shared.Options(root, mode) with { BlockStore = FileBlockStore.Instance, CacheDirectory = occupied }
            : shared.Options(root, mode) with { BlockStore = store };

        // One store instance per case: the share key compares it by reference.
        await using var writer = await FileIndex.OpenAsync(Shared(shared.Volume), TestContext.CancellationToken);
        AssertPrivateFallback(writer.Status);

        await using var cacheOnly = await FileIndex.OpenAsync(
            Shared(RootKey.FromDirectory(shared.SourcePath), CacheMode.ExistingOnly), TestContext.CancellationToken);

        Assert.AreEqual(RootState.Failed, cacheOnly.Status.State);
        Assert.AreEqual(expected, cacheOnly.Status.Failure?.Kind);
        StringAssert.Contains(cacheOnly.Status.Failure!.Message, expectedInMessage);
        Assert.IsNull(cacheOnly.Status.Block);
        Assert.IsNull(cacheOnly.Find(Path.Combine(shared.SourcePath, "a.txt"), TestContext.CancellationToken));
        AssertPrivateFallback(writer.Status);
        Assert.AreEqual(1, shared.ProductionCount);
        otherOwners.ForEach(owner => owner.Dispose());
    }

    [TestMethod]
    public async Task ExistingOnlyOpen_DuringARescanThatSecuredTheDirectory_ReportsTheOlderBlocksReason()
    {
        using var shared = new SharedScanFixture();
        var occupied = UnusablePath("file in the way");
        FileIndexOptions Shared(RootKey root, CacheMode? mode = null) =>
            shared.Options(root, mode) with { BlockStore = FileBlockStore.Instance, CacheDirectory = occupied };

        await using var writer = await FileIndex.OpenAsync(Shared(shared.Volume), TestContext.CancellationToken);
        File.Delete(occupied);
        var production = shared.HoldProduction();
        var rescan = writer.RescanAsync(TestContext.CancellationToken);
        try
        {
            await production.Entered;
            await using var cacheOnly = await FileIndex.OpenAsync(
                Shared(RootKey.FromDirectory(shared.SourcePath), CacheMode.ExistingOnly), TestContext.CancellationToken);

            Assert.AreEqual(RootFailureKind.CacheDirectoryUnusable, cacheOnly.Status.Failure?.Kind);
            StringAssert.Contains(cacheOnly.Status.Failure!.Message, occupied);
        }
        finally
        {
            production.Release();
            await rescan;
        }
    }

    [TestMethod]
    public async Task RootMissingAtOpen_SettlesOfflineWithoutThrowing()
    {
        await using var index = await FileIndex.OpenAsync(new FileIndexOptions
        {
            Root = RootKey.FromDirectory(Path.Combine(_scratch.Path, "absent")),
            CacheDirectory = UnusablePath("file in the way")
        }, CancellationToken.None);

        Assert.AreEqual(RootState.Offline, index.Status.State);
        Assert.IsNull(index.Status.Failure);
    }

    static void AssertPrivateFallback(RootStatus status)
    {
        Assert.IsNull(status.Failure);
        Assert.AreEqual(RootState.Ready, status.State);
        Assert.AreEqual(CacheLocation.PrivateFallback, status.Block!.CacheLocation);
    }

    static void AssertRefused(RootStatus status, string expectedInMessage)
    {
        Assert.AreEqual(RootState.Failed, status.State);
        Assert.AreEqual(RootFailureKind.CacheDirectoryUnusable, status.Failure?.Kind);
        StringAssert.Contains(status.Failure!.Message, expectedInMessage);
    }
}
