using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     MFTLib issue 1660: a completed block's flag is flushed only after everything it vouches for, so a power loss
///     during the flush leaves a file that an open rejects instead of one that opens with zeroed regions.
/// </summary>
[TestClass]
public sealed class BlockCompletionOrderTests : IDisposable
{
    const ulong VolumeSerial = 0x0BADF00D;

    static readonly DateTime Moment = new(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc);

    readonly TempDirectory _directory = new("mftlib-completion-order");

    public TestContext TestContext { get; set; } = null!;

    public void Dispose() => _directory.Dispose();

    BlockFile CreateFilledBlock()
    {
        var block = TestBlocks.Create(Path.Combine(_directory.Path, "T-000000000BADF00D.mlix"));
        block.Hooks._flushRangeBytes = Environment.SystemPageSize;
        var writer = new BlockWriter(block);
        Assert.AreEqual(WriteRefusal.None,
            writer.TryWriteRow(0, "root", new RowColumns(0, RowFlags.InUse | RowFlags.Directory, 16, 0, Moment.Ticks, 0)));
        Assert.AreEqual(WriteRefusal.None,
            writer.TryWriteRow(1, "file.txt", new RowColumns(0, RowFlags.InUse, 32, 10, Moment.Ticks, 0)));
        return block;
    }

    [TestMethod]
    public void Complete_FlushesTheDataThenTheFileWithTheFlagClearThenTheHeaderPageWithItSet()
    {
        using var block = CreateFilledBlock();
        var recorder = FlushRecorder.Attach(block);
        var reported = new List<long>();

        new BlockWriter(block).Complete(Moment, reported.Add, cancellationToken: TestContext.CancellationToken);

        var data = recorder.Flushes[..^2];
        Assert.IsFalse(data.Any(flush => flush.FlagSet), "the flag was set while data was still being flushed");
        var covered = 0L;
        foreach (var (start, end, _) in data)
        {
            Assert.AreEqual(covered, start);
            covered = end;
        }

        Assert.AreEqual(block.Length, covered);
        Assert.AreEqual(FlushRecorder.Flush.OfFile(flagSet: false), recorder.Flushes[^2]);
        Assert.AreEqual(FlushRecorder.Flush.OfCompleteHeader, recorder.Flushes[^1]);
        Assert.HasCount(data.Count, reported, "the header page is not a range of its own");
    }

    [TestMethod]
    public void APowerLossAfterAnyFlushButTheLast_LeavesABlockThatOpenRejects()
    {
        using var block = CreateFilledBlock();
        var recorder = FlushRecorder.Attach(block);

        new BlockWriter(block).Complete(Moment, null, cancellationToken: TestContext.CancellationToken);

        Assert.IsGreaterThan(2, recorder.ImagesAfterEachFlush.Count);
        foreach (var image in recorder.ImagesAfterEachFlush[..^1])
        {
            using var rejected = OpenImage(image, out var validation);
            Assert.IsNull(rejected, "a block with unwritten regions opened as complete");
            Assert.Contains(validation, new BlockValidationResult?[] { BlockValidationResult.Incomplete, BlockValidationResult.WrongMagic });
        }

        using (var rejected = OpenImage(recorder.ImagesAfterEachFlush[^2], out var validation))
        {
            Assert.IsNull(rejected);
            Assert.AreEqual(BlockValidationResult.Incomplete, validation, "everything but the flag is on the disk");
        }

        using var opened = OpenImage(recorder.ImagesAfterEachFlush[^1], out var accepted);
        Assert.IsNull(accepted);
        Assert.AreEqual("file.txt", NamePool.ReadRowName(opened!, 1).ToString());
    }

    [TestMethod]
    public void Complete_FlushOfTheDataFails_LeavesTheFlagClear()
    {
        using var block = CreateFilledBlock();
        block.Hooks._flushViewRange = (_, _) => 5;
        block.Hooks._synchronizeViewRange = (_, _, _) => 5;

        Assert.Throws<Exception>(() =>
            new BlockWriter(block).Complete(Moment, null, cancellationToken: TestContext.CancellationToken));

        Assert.IsFalse(block.Header.IsComplete);
    }

    [TestMethod]
    public void Complete_FlushOfTheFileFails_LeavesTheFlagClearAndTheHeaderUnwritten()
    {
        using var block = CreateFilledBlock();
        var recorder = FlushRecorder.Attach(block);
        block.Hooks._flushFile = () => throw new IOException("the device refused the flush");

        Assert.ThrowsExactly<IOException>(() =>
            new BlockWriter(block).Complete(Moment, null, cancellationToken: TestContext.CancellationToken));

        Assert.IsFalse(block.Header.IsComplete);
        Assert.IsFalse(recorder.Flushes.Any(flush => flush.FlagSet));
    }

    /// <summary>The real flush of the file, through the handle the block was created with.</summary>
    [TestMethod]
    public void Complete_WithNoSeams_LeavesABlockThatOpens()
    {
        string path;
        using (var block = CreateFilledBlock())
        {
            path = block.Path;
            new BlockWriter(block).Complete(Moment, null, cancellationToken: TestContext.CancellationToken);
            Assert.IsTrue(block.Header.IsComplete);
        }

        using var opened = BlockFile.Open(path, VolumeSerial, out var validation);
        Assert.IsNull(validation);
    }

    [TestMethod]
    public void CommitAndMarkComplete_OnAMemoryBackedBlock_ThrowsInvalidOperationException()
    {
        using var block = TestBlocks.Create();

        Assert.ThrowsExactly<InvalidOperationException>(block.CommitAndMarkComplete);
    }

    BlockFile? OpenImage(byte[] image, out BlockValidationResult? validation)
    {
        var path = Path.Combine(_directory.Path, $"image-{Guid.NewGuid():N}.mlix");
        File.WriteAllBytes(path, image);
        return BlockFile.Open(path, VolumeSerial, out validation);
    }
}
