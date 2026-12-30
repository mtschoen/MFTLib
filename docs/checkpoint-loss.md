# Checkpoint loss

Checkpoint classification, consecutive-loss count and recovery-stopped state belong to the VolumeScan, whose
`ScanBlock` records the count, the report and the proof beside the published block, and are
reported identically by every attached view. Detection labels retain their meaning. One fault queues one recovery
for the scan. A CatchUpLost event reaches every attached view; only the views requesting the watch at settlement
record it as their outstanding fault.

- Index contracts:
    - **Checkpoint loss**: opening a volume reads the live journal through the unelevated
      volume-root handle (`UsnJournalVolumeInterop`) before adopting a cached block. A block
      whose `BlockHeader.UsnNextUsn` is below the journal's `FirstUsn`, or whose
      `BlockHeader.UsnJournalIdentifier` no longer matches, cannot be resumed, so the volume cold-scans
      and `RootWatchStatus.CheckpointLoss` records the cause, the journal's allocation delta and
      maximum size, how far behind the journal the checkpoint fell, and the size
      a journal would need to be at least to have kept it (`JournalSizeArithmetic`: the
      checkpoint-to-tip span rounded up to the allocation delta, plus one more allocation delta).
      The margin follows NTFS's documented trimming behavior in CREATE_USN_JOURNAL_DATA and
      USN_JOURNAL_DATA, not a live measurement. A volume that cannot answer the query warm-starts
      and reports nothing.
      A direct scan-only source also rejects a retained cursor when the live next USN differs,
      reporting `JournalAdvanced` without `BytesBehind` or `SizeThatWouldHaveRetained`. It cannot
      catch up. Recreation and trimming take precedence over movement; an unavailable or incoherent
      observation still adopts without a report. Cache-only opens keep the snapshot unresumable.
      A faulting MFT-backed volume asks the live journal about the cursor in its current block;
      the read runs outside `StateLock`, and the result is recorded only while
      that block is still published. `JournalBrokerHost.DescribeWatchFailure` applies the same
      journal classification to a failed nonzero watch start. Neither path classifies exception
      wording, and a retained cursor or unavailable query records nothing new.
      `JournalCheckpointLoss.DetectedDuring` distinguishes `RootOpening`, `LiveWatch`, and
      `ScanCatchUp`. A report remains until a newer report replaces it or a consumer rescan clears
      it; an unrelated watch fault does not clear it. A `LiveWatch` report is retained by its
      automatic recovery rescan, because it explains why the published replacement block exists.
      The proof that a live-watch cursor cannot resume belongs to the block whose cursor was checked.
      A consumer start that sees the proof during preparation or registration returns `Failed`
      with `JournalCheckpointUnresumableException` in `RootOperationResult.Exception` and retains
      its watch request. Pending recovery, including a retry pause or an arrival revival, stays
      intact. The refusal itself schedules no recovery; if no recovery or revival remains, use
      `RescanAsync` to replace the block. A start that reaches a resumable replacement follows
      normal handle readiness without waiting for `CaughtUp`, even if the report is still present.
      A cache-only open adopts an unresumable block as a `Ready` snapshot with its report attached,
      but `StartWatchingAsync` returns `Failed` with `JournalCheckpointUnresumableException` and
      retains the watch request. After `RescanAsync` publishes a resumable block, it clears the
      refusal and starts the requested watch.
      When catch-up after a scan fails, the host checks the armed cursor against the live journal.
      A proven loss travels through `BrokerScanResult.CatchUpLoss` and
      `MftBlockProduceResult.CatchUpLoss`; the index publishes the complete block as unresumable,
      records a `ScanCatchUp` report (including `SizeThatWouldHaveRetained` when the journal was
      trimmed), and scans the root again. After three consecutive losses the internal retry
      policy stops automatic recovery. `RootWatchStatus.IsRecoveryStopped` becomes true when the
      block from the third loss is published, before the loss notification or open completion.
      A scan whose catch-up holds clears it; failed or cancelled production and stopping the watch
      preserve it. An exhausted open settles the root `Ready` with its last block
      and a subsequent watch start returns `Failed` with `JournalCheckpointUnresumableException`.
      A consumer `RescanAsync` can publish a resumable block and start the watch if requested.
      A manual or recovery rescan retries until catch-up succeeds or the root's consecutive-loss count reaches
      three; the count persists across operations, so a rescan after exhaustion gets one attempt. A recovery
      also stops retrying once no view requests the watch.
      At exhaustion, public `RescanAsync` returns `RootOperationOutcome.Failed` for that root
      with the last `JournalCatchUpLostException` in `RootOperationResult.Exception`. Its
      complete block stays queryable. A later watch start instead returns
      `JournalCheckpointUnresumableException` and retains the watch request until a successful rescan.
      Each proven attempt while a view requests the watch, and
      any that changes the root's `State`, raises `WatchFaultKind.CatchUpLost` to every attached view.
      A catch-up failure the journal cannot prove is an ordinary failed scan and carries no report.
       A [malformed journal record](architecture.md#malformed-journal-records) does not itself prove
       loss. It counts toward consecutive losses only if a journal observation independently proves
       that the armed cursor was lost.
      `JournalCheckpointLoss` keeps the checkpoint, first and next USN positions internal: the broker
      protocol carries them, report equality covers them, and `BytesBehind` and
      `SizeThatWouldHaveRetained` derive from them. `JournalCatchUpLostException` carries only
       its message; the root is the fault's `WatchFault.Root`, `WatchFault.IsRecovering` says
      whether another scan follows, and the recovery-stopped flag and the report are the root's
      `RootStatus.Watch` values, which the event that raises the fault carries in `WatchChange.Watch`.
      A stopped-loss message with a retained-size suggestion names the public
      `BrokerSession.GrowUsnJournalAsync` remedy, followed by `FileIndex.RescanAsync`.
      A bounded catch-up read that returns entries without advancing its cursor ends catch-up; the live journal
      then decides whether that is a proven ScanCatchUp loss or an ordinary failed scan.

## Identifying a refused watch start

Pattern-match `RootOperationResult.Exception` from `StartWatchingAsync` for
`JournalCheckpointUnresumableException`. Let an active watch or pending recovery continue;
otherwise, a rescan can replace the unresumable block. A retained `CheckpointLoss` describes
history and does not classify the current start failure. A broker error arriving on the watch
stream after start readiness goes through watch fault handling and does not change the start result.

## Reading a report

`RootWatchStatus.CheckpointLoss` is null when no proven loss is recorded: the watch never
lost its position, the volume could not answer the journal query, or a loss was not proven.
It is not null merely because the root warm-started: `CacheMode.ExistingOnly` adopts an
unresumable cached block with a `RootOpening` report, and an ordinary open can retain one.
When it is non-null, read two fields together:

- `Cause` says whether a journal size would have helped. `CheckpointTrimmed` means the journal
  trimmed past the checkpoint, and `SizeThatWouldHaveRetained` gives the size that would have
  kept it, or null when that size does not fit in a `long`. `JournalRecreated` means the
  journal was deleted and recreated, so no size would have helped. `JournalAdvanced` means a
  scan-only cached source found the journal moved and cannot catch up; it carries no sizes.
  Decide from `Cause`, not from whether a size is null.
- `DetectedDuring` says which check found the report: `RootOpening` (opening the cached
  block, or why a cache-only root cannot be watched), `LiveWatch` (a live watch faulted with
  its position gone) or `ScanCatchUp` (the journal outran a scan). A report can predate the
  fault a handler is processing, so treat the label as the report's origin, not as the cause
  of that fault.

`BytesBehind` is the journal's oldest retained USN minus the checkpoint. Both sizes are exact
integer arithmetic on positions read from the volume, not live measurements. Windows creates a
journal at 32 MB, which a busy system volume can wrap in minutes. A rescan is an acceptable
outcome, so show the user the size and let them decide whether a larger journal is worth it.
MFTLib never changes a journal on its own. Growth is persistent and shared with every other
journal consumer on the volume, such as Windows Search and backup agents, so offer it as an
explicit user action.

## Journal growth target

`JournalCheckpointLoss.TryGetGrowthTarget(out UsnJournalSettings target)` projects
the report into sizing for an explicit journal growth request. It succeeds only
for `CheckpointTrimmed`, with a positive representable `SizeThatWouldHaveRetained`
greater than the report's `JournalSettings.MaximumSize`, and a positive recorded
`AllocationDelta`. On success the target contains exactly that retention size and
the recorded allocation delta. On failure the output is default, including when
the retained size is null because it cannot fit in a `long`.

`GrowthTargetRefusalReason` is a nullable `JournalGrowthTargetRefusalReason`: null
exactly when the projection can supply a target, otherwise the first applicable
reason in this order:

1. `CheckpointNotTrimmed`: the cause is not `CheckpointTrimmed`.
2. `RetentionSizeUnavailable`: no retained size was recorded, including overflow.
3. `NonPositiveRetentionSize`: the recorded retention size is zero or negative.
4. `NonPositiveAllocationDelta`: the recorded allocation delta is zero or negative.
5. `RetentionSizeNotGreaterThanMaximum`: the retained size is at or below the recorded maximum.

The reason is derived from current report values, including synthetic `with` copies.
The live checkpoint check rejects nonpositive allocation deltas before creating a loss,
and its representable retained sizes are positive. Those two nonpositive guards
are reachable through `SyntheticNotifications.CreateJournalCheckpointLoss` and
`with` expressions; the other reasons can arise from production observations.

The method performs no I/O, growth or new arithmetic. It does not round again,
clamp to the recommended cap or invent a larger target. The library reports the raw journal
size that would have retained the checkpoint; the consumer owns the decision to grow.
Windows keeps no journal larger than 4 GiB. A target above that still projects, but no
growth reaches it, so offer only a rescan. The message of the `JournalCatchUpLostException`
that stops automatic recovery advises growth only up to that limit.
Query `UsnJournalSettings.QueryMaximumRecommendedSize(volume)` before elevation to inspect
the volume's recommended cap, and pass the target struct to
`BrokerSession.GrowUsnJournalAsync(volume, target, cancellationToken, allowAboveMaximumRecommendedSize)`.
Its `UsnJournalGrowthResult` classifies whether the journal grew as requested, clamped
to the recommended cap, grew above the recommended cap by explicit override, grew to less than the size
asked of Windows, which is the target rounded up to a multiple of 1 MiB
(`UsnJournalGrowthOutcome.GrewLessThanRequested`; `RequestedMaximumSize` and
`JournalSettings.MaximumSize` say what the caller requested and what was kept), was already at or above the
target (`UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget`), or kept its maximum unchanged
(`UsnJournalGrowthOutcome.Unchanged`). Growing cannot recover lost
records; rescan afterward.
