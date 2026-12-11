using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.JournalWindows;

namespace MFTLib.Tests.Index;

/// <summary>
///     Which cached checkpoints <see cref="JournalCheckpointCheck" /> calls unresumable, and
///     what it reports about them. The journal read is swapped out through
///     <c>JournalIsolation.OverrideJournalWindow</c>, so these run on every platform.
/// </summary>
[TestClass]
[DoNotParallelize]
public class JournalCheckpointCheckTests
{
    const ulong JournalIdentifier = 0xABCD;

    [TestMethod]
    [DataRow(JournalIdentifier, 1000L, 2000L, null)]
    [DataRow(JournalIdentifier, 1000L, 2001L, JournalCheckpointLossCause.JournalAdvanced)]
    [DataRow(JournalIdentifier, 1000L, 1999L, JournalCheckpointLossCause.JournalAdvanced)]
    [DataRow(JournalIdentifier, 2001L, 3000L, JournalCheckpointLossCause.CheckpointTrimmed)]
    [DataRow(99UL, 2001L, 3000L, JournalCheckpointLossCause.JournalRecreated)]
    public void Unmoved_UsesOneObservationAndPrioritizesRecreationThenTrimming(
        ulong journalIdentifier, long firstUsn, long nextUsn, JournalCheckpointLossCause? expectedCause)
    {
        var reads = 0;
        using var journal = JournalIsolation.OverrideJournalWindow(_ =>
        {
            reads++;
            return new SyntheticJournalWindow(journalIdentifier, firstUsn, nextUsn, 64, 32768);
        });
        var loss = JournalCheckpointCheck.CheckUnmoved('T', new UsnJournalCursor(JournalIdentifier, 2000),
            JournalCheckpointLossDetection.RootOpening);
        Assert.AreEqual(1, reads);
        Assert.AreEqual(expectedCause, loss?.Cause);
        if (loss is null)
        {
            return;
        }
        Assert.AreEqual(JournalCheckpointLossDetection.RootOpening, loss.DetectedDuring);
        Assert.AreEqual(2000L, loss.CheckpointUsn);
        Assert.AreEqual(nextUsn, loss.NextUsn);
        Assert.AreEqual(64L, loss.JournalSettings.AllocationDelta);
        Assert.AreEqual(32768L, loss.JournalSettings.MaximumSize);
        if (expectedCause == JournalCheckpointLossCause.JournalAdvanced)
        {
            Assert.AreEqual(0L, loss.FirstUsn);
            Assert.IsNull(loss.BytesBehind);
            Assert.IsNull(loss.SizeThatWouldHaveRetained);
            Assert.AreEqual(JournalGrowthTargetRefusalReason.CheckpointNotTrimmed, loss.GrowthTargetRefusalReason);
        }
    }

    [TestMethod]
    public void Unmoved_CannotSayAdoptsWithoutLoss()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => null);
        Assert.IsNull(JournalCheckpointCheck.CheckUnmoved('T', new UsnJournalCursor(JournalIdentifier, 2000),
            JournalCheckpointLossDetection.RootOpening));
    }

    [TestMethod]
    public void Unmoved_IncoherentObservationAdoptsWithoutLoss()
    {
        using var journal = Journal(firstUsn: 3000, nextUsn: 2000);
        Assert.IsNull(JournalCheckpointCheck.CheckUnmoved('T', new UsnJournalCursor(JournalIdentifier, 2000),
            JournalCheckpointLossDetection.RootOpening));
    }
    /// <summary>
    ///     The check does not decide which moment it is running in; its caller does, and every
    ///     loss carries whichever it was told, for both causes.
    /// </summary>
    [TestMethod]
    [DataRow(JournalCheckpointLossDetection.RootOpening)]
    [DataRow(JournalCheckpointLossDetection.LiveWatch)]
    public void EveryLossCarriesTheDetectionItsCallerPassed(JournalCheckpointLossDetection detectedDuring)
    {
        using (Journal(firstUsn: 1_000, nextUsn: 5_000))
        {
            var trimmed = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 900), detectedDuring);
            Assert.IsNotNull(trimmed);
            Assert.AreEqual(JournalCheckpointLossCause.CheckpointTrimmed, trimmed.Cause);
            Assert.AreEqual(detectedDuring, trimmed.DetectedDuring);
        }

        using (Journal(journalIdentifier: 0xFEED, firstUsn: 1_000, nextUsn: 5_000))
        {
            var recreated = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 900), detectedDuring);
            Assert.IsNotNull(recreated);
            Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, recreated.Cause);
            Assert.AreEqual(detectedDuring, recreated.DetectedDuring);
        }
    }

    [TestMethod]
    public void CheckpointStillInTheJournal_IsResumable()
    {
        using var journal = Journal(firstUsn: 1_000, nextUsn: 5_000);

        // At the oldest retained USN the checkpoint is still readable, and past it plainly so.
        Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 1_000),
            JournalCheckpointLossDetection.RootOpening));
        Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 4_000),
            JournalCheckpointLossDetection.RootOpening));
        Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 5_000),
            JournalCheckpointLossDetection.RootOpening));
    }

    [TestMethod]
    public void CheckpointTrimmedOutOfTheSameJournal_ReportsRoundedSpanPlusMargin()
    {
        using var journal = Journal(firstUsn: 1_000, nextUsn: 5_000, allocationDelta: 64);

        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 900),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNotNull(loss);
        Assert.AreEqual(JournalCheckpointLossCause.CheckpointTrimmed, loss.Cause);
        Assert.AreEqual('C', loss.Volume);
        Assert.AreEqual(900L, loss.CheckpointUsn);
        Assert.AreEqual(1_000L, loss.FirstUsn);
        Assert.AreEqual(5_000L, loss.NextUsn);
        Assert.AreEqual(64L, loss.JournalSettings.AllocationDelta);
        Assert.AreEqual(128L * 1024 * 1024, loss.JournalSettings.MaximumSize);
        // The 4100-byte span rounds to 4160, then the trimming margin adds one 64-byte delta.
        Assert.AreEqual(100L, loss.BytesBehind);
        Assert.AreEqual(4_224L, loss.SizeThatWouldHaveRetained);
        Assert.AreEqual(JournalGrowthTargetRefusalReason.RetentionSizeNotGreaterThanMaximum, loss.GrowthTargetRefusalReason);
        Assert.IsFalse(loss.TryGetGrowthTarget(out var target));
        Assert.AreEqual(default(UsnJournalSettings), target);
    }

    [TestMethod]
    public void JournalRecreated_SuggestsNoSizeBecauseNoSizeWouldHaveHelped()
    {
        using var journal = Journal(journalIdentifier: 0xFEED, firstUsn: 0, nextUsn: 200);

        // The checkpoint names a record in a journal instance that no longer exists, so its
        // USN and this journal's USNs are not comparable at all.
        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 900),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNotNull(loss);
        Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, loss.Cause);
        Assert.AreEqual(900L, loss.CheckpointUsn);
        Assert.IsNull(loss.BytesBehind);
        Assert.IsNull(loss.SizeThatWouldHaveRetained);
        Assert.AreEqual(JournalGrowthTargetRefusalReason.CheckpointNotTrimmed, loss.GrowthTargetRefusalReason);
    }

    /// <summary>
    ///     A recreated journal is reported as recreated even when the checkpoint happens to
    ///     sit inside the new journal's window: the id, not the arithmetic, decides.
    /// </summary>
    [TestMethod]
    public void JournalRecreated_OutranksACheckpointThatLooksInRange()
    {
        using var journal = Journal(journalIdentifier: 0xFEED, firstUsn: 0, nextUsn: 5_000);

        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 900),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNotNull(loss);
        Assert.AreEqual(JournalCheckpointLossCause.JournalRecreated, loss.Cause);
        Assert.IsNull(loss.SizeThatWouldHaveRetained);
    }

    [TestMethod]
    public void VolumeThatCannotAnswer_ReportsNothing()
    {
        using var journal = JournalIsolation.OverrideJournalWindow(_ => null);

        Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 0),
            JournalCheckpointLossDetection.RootOpening));
    }

    /// <summary>
    ///     Incoherent journal metadata is not evidence against the cached block, so it reports
    ///     nothing rather than forcing a rescan on numbers it cannot trust.
    /// </summary>
    [TestMethod]
    public void IncoherentJournalMetadata_ReportsNothing()
    {
        using (Journal(firstUsn: -1))
        {
            Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 10),
                JournalCheckpointLossDetection.RootOpening));
        }

        // A window that runs backwards.
        using (Journal(firstUsn: 5_000, nextUsn: 1_000))
        {
            Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 10),
                JournalCheckpointLossDetection.RootOpening));
        }

        // No allocation unit to round a suggested size to.
        using (Journal(allocationDelta: 0))
        {
            Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 10),
                JournalCheckpointLossDetection.RootOpening));
        }

        // A negative checkpoint is a corrupt block header, not a very old checkpoint.
        using (Journal())
        {
            Assert.IsNull(JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, -1),
                JournalCheckpointLossDetection.RootOpening));
        }
    }

    [TestMethod]
    public void RealisticJournalNumbers_RoundToWholeAllocationUnits()
    {
        const long megabyte = 1024 * 1024;
        using var journal = Journal(
            firstUsn: 1_000_000_000,
            nextUsn: 1_000_000_000 + (300 * megabyte),
            maximumSize: 128 * megabyte,
            allocationDelta: 64 * megabyte);

        // The 320 MB span plus one 64 MB trimming margin yields an at-least size of 384 MB.
        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 1_000_000_000 - (20 * megabyte)),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNotNull(loss);
        Assert.AreEqual(20 * megabyte, loss.BytesBehind);
        Assert.AreEqual(384 * megabyte, loss.SizeThatWouldHaveRetained);
        Assert.IsTrue(loss.SizeThatWouldHaveRetained > loss.JournalSettings.MaximumSize,
            "the hint is only worth showing when it asks for a bigger journal than the current one");
    }

    [TestMethod]
    public void TrimmedCheckpoint_UnrepresentableRetentionSize_PreservesLossWithoutHint()
    {
        using var journal = Journal(firstUsn: 1, nextUsn: long.MaxValue, allocationDelta: 64);

        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 0),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNotNull(loss);
        Assert.AreEqual(JournalCheckpointLossCause.CheckpointTrimmed, loss.Cause);
        Assert.AreEqual('C', loss.Volume);
        Assert.AreEqual(0L, loss.CheckpointUsn);
        Assert.AreEqual(1L, loss.FirstUsn);
        Assert.AreEqual(long.MaxValue, loss.NextUsn);
        Assert.AreEqual(64L, loss.JournalSettings.AllocationDelta);
        Assert.AreEqual(128L * 1024 * 1024, loss.JournalSettings.MaximumSize);
        Assert.AreEqual(1L, loss.BytesBehind);
        Assert.IsNull(loss.SizeThatWouldHaveRetained);
        Assert.AreEqual(JournalGrowthTargetRefusalReason.RetentionSizeUnavailable, loss.GrowthTargetRefusalReason);
        Assert.IsFalse(loss.TryGetGrowthTarget(out var target));
        Assert.AreEqual(default(UsnJournalSettings), target);
    }

    [TestMethod]
    public void TrimmedCheckpoint_LargestAlignedRetentionSize_RemainsExact()
    {
        const long largestAlignedSize = long.MaxValue - 63;
        using var journal = Journal(firstUsn: 1, nextUsn: largestAlignedSize - 64, allocationDelta: 64);

        var loss = JournalCheckpointCheck.Check('C', checkpoint: new UsnJournalCursor(JournalIdentifier, 0),
            JournalCheckpointLossDetection.RootOpening);

        Assert.IsNotNull(loss);
        Assert.AreEqual(largestAlignedSize, loss.SizeThatWouldHaveRetained);
        Assert.IsNull(loss.GrowthTargetRefusalReason);
        Assert.IsTrue(loss.TryGetGrowthTarget(out var target));
        Assert.AreEqual(largestAlignedSize, target.MaximumSize);
        Assert.AreEqual(64L, target.AllocationDelta);
    }
}
