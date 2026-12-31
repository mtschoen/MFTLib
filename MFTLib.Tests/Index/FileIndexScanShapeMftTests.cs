using System.Text.RegularExpressions;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>The scan shape cases over MFT roots, whose warm start reads the process-wide journal override.</summary>
[TestClass]
[DoNotParallelize]
public sealed class FileIndexScanShapeMftTests : FileIndexScanShapeTestBase
{
    IDisposable? _journalScope;
    int _mftProductions;

    [TestInitialize]
    public void InstallJournalWindow()
    {
        _journalScope = JournalIsolation.OverrideJournalWindow(
            _ => new SyntheticJournalWindow(7, 100, 4096, 4096, 65536));
    }

    [TestCleanup]
    public void ReleaseJournalWindow()
    {
        _journalScope?.Dispose();
        _journalScope = null;
    }

    FileIndexOptions MftOptions(bool includeFreed, List<string> diagnostics,
        CacheMode mode = CacheMode.Persistent) => new FileIndexOptions
        {

            CacheDirectory = Cache,
            BlockStore = MemoryCache.Store,
            CacheMode = mode,
            MftSource = new MftIndexSource(ProduceMft, includeFreed: includeFreed),
            Diagnostics = diagnostics.Add
        }.WithSyntheticRoot(SyntheticRoot.Create(new VolumeKey('T'), RootA, 123));

    Task<MftBlockProduceResult> ProduceMft(MftBlockProduceRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _mftProductions++;
        // aislop-ignore-next-line dotnet/IDISP001 -- ownership moves to the returned result; the catch disposes it on failure
        var block = TestBlocks.Create(request.BlockPath, ProducerKind.Mft, 16, 1024,
            volumeSerial: request.VolumeSerial, rootRow: 5,
            deleteOnClose: request.DeleteOnClose, cacheTag: request.CacheTag,
            scanShape: request.ScanShape, store: request.Store);
        try
        {
            var writer = new BlockWriter(block);
            Assert.AreEqual(WriteRefusal.None, writer.TryWriteRow(5, ".",
                new RowColumns(5, RowFlags.InUse | RowFlags.Directory, 0, 0, Moment.Ticks, 1)));
            writer.SetJournalCursor(new UsnJournalCursor(7, 4096));
            writer.Complete(Moment, null, cancellationToken: CancellationToken.None);
            return Task.FromResult(new MftBlockProduceResult(block, 0));
        }
        catch
        {
            block.Dispose();
            throw;
        }
    }

    [TestMethod]
    public async Task OneNameCache_RecordsWrongScanShapeAndColdScans()
    {
        var diagnostics = new List<string>();
        var options = MftOptions(false, diagnostics);
        MemoryCache.Store.PrepareDirectory(Cache);
        byte[] oneNameShape = [1, 0, 0, 0, 0];
        var previous = await ProduceMft(new MftBlockProduceRequest
        {
            Store = MemoryCache.Store,
            Volume = 'T',
            VolumeSerial = 123,
            BlockPath = TestBlocks.CanonicalPath(Cache, new VolumeKey('T'), 123),
            ScanShape = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(
                System.Security.Cryptography.SHA256.HashData(oneNameShape))
        }, TestContext.CancellationToken);
        previous.Block.Dispose();

        await using var reopened = await FileIndex.OpenAsync(options, TestContext.CancellationToken);
        Assert.IsTrue(RecordedWrongScanShape(diagnostics));
        Assert.AreEqual(BlockOrigin.ProducedByScan, reopened.Status.Block?.Origin);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "IncludeFreed")]
    public async Task ChangingAnMftOption_RecordsWrongScanShapeAndColdScans(bool includeFreed)
    {
        var diagnostics = new List<string>();
        await using (var first = await FileIndex.OpenAsync(MftOptions(false, diagnostics), TestContext.CancellationToken))
        {
            Assert.AreEqual(RootState.Ready, first.Status.State);
        }

        await using var reopened = await FileIndex.OpenAsync(MftOptions(includeFreed, diagnostics),
            TestContext.CancellationToken);

        Assert.IsTrue(RecordedWrongScanShape(diagnostics));
        Assert.AreEqual(BlockOrigin.ProducedByScan, reopened.Status.Block?.Origin);
        Assert.AreEqual(2, _mftProductions);
    }

    [TestMethod]
    public async Task MftRoots_IgnoreTheWalkOptions()
    {
        var diagnostics = new List<string>();
        await using (var first = await FileIndex.OpenAsync(MftOptions(false, diagnostics), TestContext.CancellationToken))
        {
            Assert.AreEqual(RootState.Ready, first.Status.State);
        }

        await using var reopened = await FileIndex.OpenAsync(MftOptions(false, diagnostics) with
        {
            DirectoryWalk = new DirectoryWalkOptions
            {
                PruneDotDirectories = true,
                PrunedDirectoryNames = ["build"],
                PrunedDirectoryNamePatterns = [new Regex(@"^\.git$", RegexOptions.IgnoreCase)]
            }
        }, TestContext.CancellationToken);

        Assert.IsFalse(RecordedWrongScanShape(diagnostics));
        Assert.AreEqual(BlockOrigin.WarmStartedFromCache, reopened.Status.Block?.Origin);
        Assert.AreEqual(1, _mftProductions);
    }

    [TestMethod]
    public async Task AProducerReturningAnotherShape_FailsTheRoot()
    {
        var diagnostics = new List<string>();
        var options = MftOptions(false, diagnostics) with
        {
            MftSource = new MftIndexSource((request, token) => ProduceMft(request with { ScanShape = request.ScanShape + 1 }, token))
        };

        await using var index = await FileIndex.OpenAsync(options, TestContext.CancellationToken);

        var status = index.Status;
        Assert.AreEqual(RootFailureKind.ProducerFailed, status.Failure?.Kind);
        Assert.Contains("scan shape", status.Failure?.Message!);
    }
}
