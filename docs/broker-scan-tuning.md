# Sizing broker scans

Reference material for [the broker integration guide](broker-integration.md):
planning a cold-scan block, understanding the broker's parse-thread budget, and
recovering when the journal outruns scan catch-up.

## Sizing the block

Before a cold scan, the producer queries the elevated broker
for the volume's MFT geometry and creates a file-backed named section at the
`MftBlockProduceRequest` path. `BrokerProcess.ScanVolumeAsync` takes the request
directly and reads the path, volume serial, delete-on-close choice, cache tag, scan
shape and minimum capacities from it.

`MFTLib/Sources/MftBlockCapacity.cs` (`MftBlockCapacity.Plan`) estimates rows from `MftRecordCount`, with a minimum of
65,536 when information is absent or smaller. Slot capacity adds 25 percent or
65,536 rows, whichever is larger. The name pool reserves 24 bytes per slot, at
least one mebibyte, rounded up to a page. Name entries are one per slot up to
2,000,000 slots and one per five slots beyond that. A scan starts with no link region; the accepted-link preflight plans
its final capacity once, and the client extends its mapping before writing the link batches. If a scan exhausts name entries
or the name pool and the exhausted region can grow, that attempt skips the posting
build and its `Indexing` sample. The producer retries with more space. A retry that
fits builds postings on the client and reports `Indexing`. A block published with the capacity-exhausted
flag, from row exhaustion or a region at its limit, also builds postings and reports
`Indexing`. Treat its skipped records as a reason to rescan.

The broker protocol carries only `MftValidDataLength` and `BytesPerFileRecordSegment`
for that query. The internal client derives `MftRecordCount` from that geometry.

## Concurrent scans and parse threads

Every scan has its own volume channel. The host owns one process-wide parse-thread
budget equal to its processor count. At most that many scans run at once, so
every admitted scan has at least one parse thread; additional scan channels wait
in admission order and continue receiving heartbeats.

When `n` scans run, the host divides the budget among them. Each scan gets the
processor count divided by `n`, with the remainder assigned in admission order.
Whenever a scan starts, finishes, or is cancelled, the host rebalances every
running scan's `ParseThreadAllowance`.

The native parser reads its current allowance at the start of every MFT chunk.
A chunk already in progress finishes with the count
it started with, so admission can make the total briefly exceed the processor
count for at most one chunk. Callers do not choose a thread count:
`MftScanOptions`, `MftBlockProduceRequest`, and the broker wire request carry
none. The same allocator governs open scans, scans requested through `RescanAsync`
for one or more root keys, and automatic recovery scans.

## Lost scan catch-up

The host captures a journal cursor before scanning, completes the block, and
then reads catch-up from that cursor in bounded chunks. Each successful bounded
read that advances the cursor restarts the channel's progress clock. A read that
returns entries without advancing its cursor fails catch-up instead of accepting
duplicate entries.

When catch-up fails, the host asks the live journal whether the armed cursor is
gone. A proven trimmed or recreated journal produces a catch-up-loss result. A
cursor that is still retained, or a journal query that cannot answer, leaves the
failure as an ordinary scan error.

`FileIndex` publishes the complete block from a proven loss, marks it
unresumable, raises `WatchFaultKind.CatchUpLost` when the watch is requested, and rescans
the root. A successful catch-up clears `RootWatchStatus.IsRecoveryStopped`.
When consecutive losses exhaust the internal retry policy, the flag is set before
loss notification or open completion, automatic retries stop,
and the block stays queryable but cannot be watched. A manual or recovery rescan
at the limit leaves the root `WatchState.Faulted`. During
`FileIndex.OpenAsync`, the same retry loop settles the root `RootState.Ready`
with the last block at the limit rather than failing the whole open, while its
watch catch-up state is already `WatchState.Faulted`. A later
`StartWatchingAsync` is refused until `RescanAsync` succeeds. The refusal retains
the watch request, so a successful rescan clears the refusal and starts the watch.
Failed or cancelled production and stopping the watch do not clear recovery exhaustion.

The `JournalCheckpointLoss` report in the volume's `RootWatchStatus.CheckpointLoss` tells the
consumer what happened. `loss.TryGetGrowthTarget(out var target)` returns the recorded
retention size and allocation delta when an eligible growth target exists. It returns
false for non-trimming losses, absent or nonpositive retention sizes, targets at or
below the recorded maximum, or nonpositive allocation deltas. `loss.GrowthTargetRefusalReason`
explains refusal and is null when a target exists. The library reports the raw size that
would have retained the checkpoint; the consumer decides whether to grow. Windows keeps no
journal larger than 4 GiB, so when the target is above that, rescan without offering growth.
Before elevating, a consumer can call `UsnJournalSettings.QueryMaximumRecommendedSize(loss.Volume)`
to inspect the volume's recommended cap. After user consent, grow through
`BrokerSession.GrowUsnJournalAsync(loss.Volume, target, cancellationToken, allowAboveMaximumRecommendedSize)`
and inspect the returned `UsnJournalGrowthResult.Outcome`. Then rescan the
volume. Journal growth cannot recover records already discarded, so the rescan is
required. If watching had been refused over the unresumable block, the successful
rescan clears the refusal and starts the requested watch.
