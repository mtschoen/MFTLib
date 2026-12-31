using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>Completion flushes a block to its file unless it was created delete-on-close.</summary>
[TestClass]
public sealed class BlockCompletionFlushTests : IDisposable
{
    readonly TempDirectory _tempDirectory = new("mftlib-completion-flush");

    public TestContext TestContext { get; set; } = null!;

    public void Dispose() => _tempDirectory.Dispose();

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    public void ReleasedSectionName_StillAllowsTheWatchToCommitItsBootMark()
    {
        var section = NamedBlockSection.BuildSectionName('T');
        var path = Path.Combine(_tempDirectory.Path, "watch.mlix");
        var (block, lifetime) = NamedBlockSection.Create(
            TestBlocks.Options(path, ProducerKind.Mft, deleteOnClose: false), section);
        using (block)
        {
            lifetime.Dispose();
            Assert.ThrowsExactly<FileNotFoundException>(() => NamedBlockSection.OpenExisting(section, false));
            var writer = new BlockWriter(block);
            writer.MarkOpenForThisBoot();
            Assert.AreEqual(BootIdentity.Current, block.Header.OpenBootIdentity);
            writer.MarkClosed();
            Assert.AreEqual(0UL, block.Header.OpenBootIdentity);
        }
        using var exclusive = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.IsFalse(exclusive.IsInvalid);
    }

    [TestMethod]
    [DataRow(true, false, DisplayName = "delete-on-close skips the flush")]
    [DataRow(false, true, DisplayName = "a kept block flushes")]
    public void Complete_FlushesOnlyABlockAnotherOpenCanReadBack(bool deleteOnClose, bool expectFlush)
    {
        using var block = TestBlocks.Create(Path.Combine(_tempDirectory.Path, $"{deleteOnClose}.mlix"),
            deleteOnClose: deleteOnClose);
        var flushedRanges = 0;

        new BlockWriter(block).Complete(new DateTime(2026, 12, 6, 0, 0, 0, DateTimeKind.Utc), _ => flushedRanges++,
            cancellationToken: TestContext.CancellationToken);

        Assert.IsTrue(block.Header.IsComplete);
        Assert.AreEqual(deleteOnClose, block.DeletesOnClose);
        Assert.AreEqual(expectFlush, flushedRanges > 0);
    }

    // Opening by name does not inherit the client's delete-on-close flag, so the request carries it.
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    [DataRow(true, false, DisplayName = "uncached client block is not flushed")]
    [DataRow(false, true, DisplayName = "cached client block is flushed and left for the client to mark")]
    public void BrokerSectionWrite_FlushesOnlyACachedBlock(bool deleteOnClose, bool expectFlush)
    {
        var sectionName = NamedBlockSection.BuildSectionName('C');
        var (block, lifetime) = NamedBlockSection.Create(
            TestBlocks.Options(Path.Combine(_tempDirectory.Path, $"section-{deleteOnClose}.mlix"), ProducerKind.Mft,
                128, 1024, volumeSerial: 123, rootRow: 5, deleteOnClose: deleteOnClose),
            sectionName);
        using (block)
        using (lifetime)
        {
            var steps = new RecordingOperationReporter();
            var completeDuringFlush = false;
            var observer = new FlushObserver(steps, () => completeDuringFlush |= block.Header.IsComplete);
            using var source = RowWriting.Source([[new MftRecord(5, 5, new MftRecordFields(3), ".")]]);

            new RealBlockSectionWriter(new FakeTimeProvider()).Write(new BlockSectionTarget(sectionName, deleteOnClose),
                new UsnJournalCursor(7, 100), source, new MftScanOptions(),
                new BlockWriteReporting(null, observer), CancellationToken.None);

            Assert.AreEqual(deleteOnClose, block.Header.IsComplete, "the host cannot commit a cached block's file");
            Assert.IsFalse(completeDuringFlush, "the shared section was marked complete before its data was flushed");
            Assert.AreEqual(expectFlush, steps.Count(MftBlockScan.FlushStep) > 0);
        }
    }

    /// <summary>Runs <paramref name="flushed" /> after each flushed range of the block.</summary>
    sealed class FlushObserver(ISourceOperationReporter inner, Action flushed) : ISourceOperationReporter
    {
        public void WaitingOnVolume() => inner.WaitingOnVolume();

        public void Processing(string stepName)
        {
            inner.Processing(stepName);
            if (stepName == MftBlockScan.FlushStep)
            {
                flushed();
            }
        }
    }
}
