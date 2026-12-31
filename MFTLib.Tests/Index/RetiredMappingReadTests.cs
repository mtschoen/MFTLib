using System.Runtime.CompilerServices;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 1638: a growth and a full collection land inside an operation that reads a mapping without a borrow.
///     The operation holds the mapping it loaded, so the collection leaves it mapped until the operation ends. Each case
///     checks the release state before it touches the mapping again, so a lost reference fails the test instead of the
///     process. The runtime ends a local's life at its last use in optimized code only, so each case runs the production
///     method inlined into a method that is compiled optimized from its first call.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class RetiredMappingReadTests : IndexTreeTestBase
{
    protected override bool UsesMemoryTree => true;

    protected override bool SeedDocuments => false;

    public TestContext TestContext { get; set; } = null!;

    [TestCleanup]
    public void ResetOverrides()
    {
        FileEntry.Dependencies.ResetToDefaults();
        InterruptedSizeRead._afterLoad = null;
    }

    Task<WatchGrowthFixture> OpenAsync() =>
        WatchGrowthFixture.OpenAsync(CacheDirectoryPath, TreeRoot, UniqueVolumeSerial, store: CacheStore,
            directorySource: MemoryTree, cancellationToken: TestContext.CancellationToken);

    static FileEntry File(WatchGrowthFixture fixture) =>
        fixture.Index.Search(new SearchQuery("a.txt", NameMatchMode.Exact), CancellationToken.None).Single();

    /// <summary>What lands inside one operation, and the release state of the mapping it retired there.</summary>
    sealed class Interruption(WatchGrowthFixture fixture)
    {
        internal RootBlockRelease? Retired { get; private set; }

        internal void Strike() => Retired = RetireAndCollect(fixture);

        /// <summary>Collects without waiting any longer once <paramref name="finalizerBlocked" /> says the finalizer thread is parked.</summary>
        internal void StrikeUntil(Task finalizerBlocked, CancellationToken cancellationToken)
        {
            Retired = fixture.CurrentRelease();
            Assert.IsTrue(fixture.GrowAsync().IsCompletedSuccessfully);
            Task.WaitAny([Task.Run(Finalization.CollectAndFinalize, cancellationToken), finalizerBlocked], cancellationToken);
        }
    }

    /// <summary>Retires the mapping the interrupted operation loaded, collects, and requires it to be mapped still.</summary>
    static RootBlockRelease RetireAndCollect(WatchGrowthFixture fixture)
    {
        var retired = fixture.CurrentRelease();
        var growth = fixture.GrowAsync();
        Assert.IsTrue(growth.IsCompletedSuccessfully, "nothing else holds the write gate, so the growth never waits");
        Finalization.CollectAndFinalize();
        Assert.AreNotSame(retired, fixture.CurrentRelease());
        Assert.IsFalse(retired.IsReleaseStarted, "the mapping was released under the operation reading it");
        return retired;
    }

    static void AssertReleasedOnceTheOperationEnded(RootBlockRelease? retired)
    {
        Finalization.CollectAndFinalize();
        Assert.IsTrue(retired!.IsReleaseComplete, "the finished operation still held the retired mapping");
    }

    /// <summary>The size read of <see cref="FileEntry.Size" />, stopped after the mapping is loaded and before the row is read.</summary>
    readonly struct InterruptedSizeRead : FileEntry.IMappingRead<long>
    {
        internal static Action? _afterLoad;

        public static long Read(in FileEntry entry, PinnedRootBlock pinned)
        {
            _afterLoad?.Invoke();
            return pinned.Block.Rows[(int)entry.RowIndex].Size;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    static long ReadSizeOptimized(FileEntry entry) => entry.Read<InterruptedSizeRead, long>();

    [TestMethod]
    public async Task AGetterInterruptedByAGrowthAndACollection_ReadsTheMappingItLoaded()
    {
        await using var fixture = await OpenAsync();
        var entry = File(fixture);
        var interruption = new Interruption(fixture);
        InterruptedSizeRead._afterLoad = interruption.Strike;

        var size = ReadSizeOptimized(entry);

        Assert.AreEqual(10L, size);
        AssertReleasedOnceTheOperationEnded(interruption.Retired);
    }

    /// <summary>
    ///     A row's read keeps the enumeration's borrow, and so its mapping, even when the enumerator is unreachable because
    ///     its caller never disposed it.
    /// </summary>
    [TestMethod]
    public async Task ARowOfAnAbandonedEnumeration_ReadsTheMappingItWasPulledFrom()
    {
        await using var fixture = await OpenAsync();

        try
        {
            var (size, retired) = ReadARowAcrossAGrowth(fixture, new SearchQuery("a.txt", NameMatchMode.Exact));

            Assert.AreEqual(10L, size);
            AssertReleasedOnceTheOperationEnded(retired);
        }
        finally
        {
            // Only a collection returns the abandoned borrow, and disposing the index waits for it.
            Finalization.CollectAndFinalize();
        }
    }

    /// <summary>
    ///     Builds the row in its own frame, so that nothing but the row's fields refers to the enumeration: a row copied out
    ///     of an enumerator leaves a stack slot behind that would hold it for the whole method.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    static (long Size, RootBlockRelease Retired) ReadARowAcrossAGrowth(WatchGrowthFixture fixture, SearchQuery query)
    {
        var pinned = PinnedRootBlock.Current(fixture.RootBlock);
        var row = new IndexRow(pinned, WatchGrowthFixture.FileRow, in pinned.Block.Rows[(int)WatchGrowthFixture.FileRow],
            nameId: 0, BeginEnumeration(fixture, query), advanceVersion: 0);
        var retired = RetireAndCollect(fixture);
        return (row.Size, retired);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static RowEnumerationResources BeginEnumeration(WatchGrowthFixture fixture, SearchQuery query) =>
        RowEnumerationResources.ForSingle(fixture.Index.BeginQuery(CancellationToken.None), query);

    /// <summary>A by-id open borrows the mapping's volume handle, which the mapping's release closes.</summary>
    [TestMethod]
    public async Task AnOpenInterruptedByAGrowthAndACollection_KeepsTheVolumeHandleItNamed()
    {
        await using var fixture = await OpenAsync();
        var entry = File(fixture);
        var interruption = new Interruption(fixture);
        FileEntry.Dependencies._openById = (_, _, _, _) =>
        {
            interruption.Strike();
            return System.IO.File.OpenHandle(typeof(RetiredMappingReadTests).Assembly.Location, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        };

        using (OpenOptimized(entry, TreeRoot))
        {
            AssertReleasedOnceTheOperationEnded(interruption.Retired);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    static SafeFileHandle OpenOptimized(FileEntry entry, string anyPathOnVolume) =>
        FileEntry.OpenHoldingTheMapping(entry.RootBlock.Mapped, anyPathOnVolume, entry.RowIndex, sequenceNumber: 0,
            FileAccess.Read);

    /// <summary>A trim holds an access scope, so releasing its mapping meanwhile would park the finalizer thread on it.</summary>
    [TestMethod]
    public async Task ATrimInterruptedByAGrowthAndACollection_KeepsItsMapping()
    {
        await using var fixture = await OpenAsync();
        var interruption = new Interruption(fixture);
        var finalizerBlocked = new TaskCompletionSource();
        fixture.Block.Hooks._disposeStarted = waits =>
        {
            if (waits)
            {
                finalizerBlocked.TrySetResult();
            }
        };
        fixture.Block.Hooks._trimViewRange = (_, _) =>
        {
            interruption.StrikeUntil(finalizerBlocked.Task, TestContext.CancellationToken);
            return 0;
        };

        Assert.IsTrue(TrimOptimized(fixture.RootBlock.Mapped));

        Assert.IsFalse(finalizerBlocked.Task.IsCompleted, "the finalizer thread waited for the trim");
        AssertReleasedOnceTheOperationEnded(interruption.Retired);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization | MethodImplOptions.NoInlining)]
    static bool TrimOptimized(MappedBlock lineage) => lineage.TryReleaseResidentPages();
}
