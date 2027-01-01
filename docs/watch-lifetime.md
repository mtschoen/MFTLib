# Watch lifetime

Eligible views with one share key attach to one `VolumeScan`; walks and dumps own private scans.
Four classes of the scan hold the watch. `ScanWatch` runs it: start, pump, stop, derived
state and events. `WatchCatchUp` checks and refuses unresumable checkpoints, tracks lost-catch-up
retries and failed starts without an instance, and resolves catch-up waits between instances.
`WatchRequests` records every view's request, the pending starts and the
outstanding faults, and is the only writer of the per-view fault and drain records, which stay on the
view. `WatchRecovery` runs the automatic recovery and owns its ticket, its phase and the
volume-arrival subscription. All four keep their state under the scan's `StateLock`. The pump writes
the block only through `ScanBlock`, which owns the checkpoint facts; `VolumeScan` runs the rescan a
recovery asks for, through `BlockProduction` and the same commit as any scan. Each `IndexView` owns
its delivery lock. See [scan and view ownership](architecture.md#scan-and-view-ownership) for all
eight classes and what each takes, and [volume scan sharing](api-decisions.md#volume-scan-sharing)
for the key and open/close rules.

Manual RescanAsync calls join the pending request until it takes the lifecycle gate. A call after that point queues
the next production: at most one runs and one is pending. Caller cancellation or view disposal ends only that wait;
the last departing waiter cancels and drains production, preserving canonical restoration and post-commit restart.
Publication reads each waiter's own token and its view's disposed flag under the state lock, not cancellation
callbacks: when every waiter is cancelled or disposed, the rescan cancels and keeps the snapshot and watch.
Each view's watch request is an object admitted by its first start after a withdrawal. Concurrent starts on the same
view join that request and count their pending starts on it. A cancelled start ends only its own wait with its own
`OperationCanceledException` and withdraws that request only when it is still the view's current request, no sibling
start on it remains pending and no start on it ever settled without cancelling. Once any start on the request has
settled, a failed or refused one included, a cancelled start never withdraws it, whichever attempt either joined; only
a stop, the view's disposal or a rescan that publishes a block that cannot be watched does. A start whose request was stopped meanwhile
still ends with `OperationCanceledException` (returned as a `Failed` result unless the caller's own token was cancelled)
even when another view carries the shared start to readiness.
Automatic recovery is one ticket per scan and does not join manual requests.

- Index contracts:
    - **Root identity and lifecycle admission**: `VolumeKey` is an ASCII letter normalized once to upper
      case, with implicit conversion from `char` and no string conversion, and `RootKey` is a volume or a directory path that
      widens implicitly from it. The default of either is invalid.
      Each `FileIndex` coordinates one root (`FileIndexOptions.Root`). Start, stop, catch-up wait and rescan each expose one method taking
      `(CancellationToken cancellationToken)`, the token required, and returning
      `Task<RootOperationResult>`. Caller cancellation and disposal at
      admission fail the call; operational failures are returned in `RootOperationResult.Exception`. Disposal after
      admission cancels an admitted start or rescan as a `Failed` result carrying
      `OperationCanceledException`; it cancels a catch-up wait with `OperationCanceledException`.
    - **Event identity and reported volume**: `WatchChange.Root` and `WatchFault.Root` are the receiving view's
      `RootStatus.Root`. `RootStatus.Volume` is the `VolumeKey` of the volume under that root,
      fixed at open and read under the state lock with the other status fields; rescans and replacement publication leave it unchanged. A bound directory view whose directory is
      absent from the published block (at open or after a journal batch) reads `Offline` and retains its volume. It is
      null for a blockless root rejected as absent at open, a root with no lettered volume and dump sources.
    - **Reported volume serial**: `RootStatus.VolumeSerial` publishes the containing volume's full 64-bit serial resolved at
      open, with zero represented as null. It is null for a blockless root rejected as absent at open and whenever the
      platform reports none, including Linux roots, network shares, unlettered mounts, unavailable volumes and dump
      sources. A directory view attached to the volume block whose directory row is absent from that block retains its
      resolved serial while `Offline`, whether on its first status at open or later. No substitute identity is supplied.
    - **Fault recovery classification**: `WatchFault.IsRecovering` is true for `Volume` and
      `Apply`, and for `CatchUpLost` only when the loss did not stop automatic recovery. It is false for
      `Subscriber`, `Channel`, `Recovery`, `RescanRestart` and `CapacityExhausted`. It describes recovery
      associated with that notification, not the root's subsequent live-watch health.
      A `Subscriber` fault leaves the watch running. Every fault names the receiving view's root;
      `WatchChanged` runs after status has been updated.
      During `Recovering`, queries use the current complete block, which may lag the volume.
      `Faulted` covers failed recovery, channel loss, refused start and exhausted catch-up;
      inspect `FailureMessage` and the fault exception before starting or rescanning again.
      Observe automatic recovery rather than starting a competing lifecycle operation.
      Pipe EOF, failure, stall or invalid frames report `WatchFaultKind.Channel` with an
      `IOException` and no automatic recovery; reconnect the process when needed, then
      rescan or reopen the affected state. A host-reported root error is `WatchFaultKind.Volume`.
    - **One snapshot shape**: `RootStatus.Watch` and `WatchChange.Watch` are the same
      `RootWatchStatus`, built by one helper under `StateLock`, so a consumer seeds its history
      from `Status.Watch` and applies events by the same `Version` check. The version is
      exact, including zero. `WatchChange.Fault` exists only on events: a snapshot retains
      `Watch.FailureMessage`, never a fault.
    - **Catch-up recovery exhaustion**: `RootWatchStatus.IsRecoveryStopped` records exhausted
      automatic recovery from consecutive scan catch-up losses, independently of watch requests
      and refused-start faults. It becomes true when the third consecutive lost block is published,
      before loss notification or open completion. Successful catch-up publication clears it with
      the internal count reset; failed or cancelled production, no-block scans, and stopping the watch
      preserve it. An unresumable refusal alone does not set it.
    - **Watch start readiness**: `StartWatchingAsync(token)` returns once the root's channel is connected and
      `StartWatch` is written, the handle is published and its pump is scheduled. It does
      not wait for the backlog; `WaitForCatchUpAsync` follows the root's caught-up marker.
    - **Watch source**: a root's watch starts through `FileIndexOptions.MftSource`'s watch
      source, the same object that produced the root's block. A null `MftSource` or a source
      with no watch capability makes start `NotApplicable`, with no failure exception and
      without recording a watch request. A root with no MFT-backed block has the same result.
      A watch-capable source's failed start returns `Failed` with its original exception. A start
      refused because the published checkpoint is unresumable returns `Failed` with
      `JournalCheckpointUnresumableException`.
      When a live-watch fault proves the published block's cursor is lost, a consumer start
      that reaches either preparation or registration before the block is replaced returns
      that same typed refusal. It retains its watch request and leaves any
      recovery retry pause or arrival revival intact. The refusal does not wait for recovery or
      schedule a new attempt. If no recovery or revival remains, `RescanAsync` can replace the block.
      A start that reaches a resumable replacement has normal handle readiness, even when
      automatic recovery retained the diagnostic report.
    - **Watch and catch-up lifetime**: each MFT-backed VolumeScan has one
      internal `IIndexVolumeWatch`, pump, stop source, and catch-up slot, shared by its attached views. `StartWatchingAsync(token)` begins at
      `WatchState.CatchingUp`; journal batches through the tip captured at start are applied
      before `VolumeCaughtUp` moves the root to `CaughtUp`. While catching up, `RootWatchStatus.CatchUpFraction`
      holds the latest sample for that instance: USN distance replayed from its armed cursor to that fixed tip.
      Samples follow application of their batch and are throttled; no sample is interpolated between batches.
      A successful nonempty replay reports `1.0` while still `CatchingUp`, then `CaughtUp` as a separate event.
      The fraction is null before the first sample, for immediate caught-up starts and outside `CatchingUp`.
      Stop or replacement clears it, and failed or cancelled rescan production preserves the running watch's sample.
      To include catch-up in a duration, a consumer measures from before starting the watch through its wait on its own
      monotonic clock. `WaitForCatchUpAsync(token)` follows that instance:
      its result succeeds when the root catches up and is `Failed` with the watch fault or the cancellation
      of an instance retired by stop or rescan. Disposal cancels the wait. A pump that reads a fault first asks the
      live journal whether the watch's position is still in it, while the root still reads as it did; a stop or a
      replacement commit in that window wins, and the fault is dropped with the watch. A start in that window does not
      join the ended watch: it waits for the fault to settle and the watch to drain, then runs its own attempt.
      Automatic recovery yields the lifecycle gate to an admitted start with a waiter unless the published checkpoint
      is unresumable or its `LiveWatch` checkpoint loss is proven. It rechecks eligibility
      if every caller cancels before the start takes the gate, and is superseded
      when a consumer start registers after draining the ended watch. A check that throws reports no loss and changes
      nothing else about the fault. The fault,
      its `LiveWatch` checkpoint loss and its recovery ticket (`Recovering`) are then recorded in one state-lock section,
      then the failed result settles, then `WatchChanged` is raised, so a consumer reading `Status` from
      the failed result sees the same state a `WatchChanged` handler sees. A stop between that section and the
      settled wait retains the watch's fault in the wait's result. A `Volume` or
      `Apply` fault publishes `Recovering` in its one event and automatically rescans and
      restarts the root. A recovery rescan that produces no block while the volume reads not ready
      (detached, replugged or remounting) is retried after pauses of 1, 2, 4, 8 and 15 seconds
      on the index's `TimeProvider`, about 30 seconds in all; the root reads `Recovering` throughout,
      the lifecycle gate is released during each pause, and a stop, fresh watch start, rescan or disposal ends
      the pause and abandons the remaining retries. A start refused over an unresumable checkpoint leaves
      the pause and retries in place. A rescan that produces no block while the volume
      reads ready is re-attempted at once, with no pause and without using a retry, once per
      recovery, since a volume that came back after the scan failed reads ready too; a second such
      failure stands. Any other recovery scan failure and a failure of the last retry do not retry,
      so one recovery runs at most seven scans. A second `Volume` or `Apply` fault before the
      restarted watch reaches `CaughtUp` (a second `Channel` fault stays `Channel`), or a failed
      recovery scan, raises a `Recovery` fault and leaves the root `Faulted` until a consumer
      calls `RescanAsync(token)` (or `StartWatchingAsync(token)`, unless the published block's
      live-watch checkpoint loss is proven, in which case only `RescanAsync(token)` works); a
      failed automatic restart likewise reads `Faulted`, never `NotStarted`. `Channel` faults
      never recover.
      Automatic recovery also hears the operating system announce that a volume arrived (on Windows,
      `CM_Register_Notification` on the volume device interface class, registered unelevated in the
      process hosting the index while some root's recovery needs it and released when none does; other
      platforms have no signal). An arrival names no root and can precede its drive letter by seconds,
      so it is a wake-up, never a promise: a root in a retry pause probes its volume and rescans at
      once only when it reads ready, and otherwise keeps the pause's original deadline and the
      remaining schedule. A root whose last retry failed with the volume still absent, and only such
      a root, stays `Faulted` with `WatchFaultKind.Recovery` until either a consumer acts or an
      arrival revives it: the arrival queues a fresh automatic recovery, which publishes `Recovering`
      and runs the same retry schedule, while the faulted watch and its block are still the root's
      and the watch is still requested; an arrival that lands while a recovery whose last rescan
      produced no block is ending revives it the same way as soon as it ends, never lost between
      them. A stop, fresh watch start, rescan or disposal clears that standing
      revival, and wins over a revived recovery as over any other. A start refused over an unresumable
      checkpoint leaves the revival in place. A root has at most one recovery,
      and an arrival during it only wakes its pauses, so repeated arrivals never overlap recoveries.
      A platform that refuses the registration is reported once per recovery to every attached
      view's `FileIndexOptions.Diagnostics` (equal sinks once), and recovery then retries on its schedule only.
      A rescan keeps a healthy watch and its pending catch-up waits attached throughout
      production. Failed or cancelled production leaves them untouched; retirement cancels
      pending waits when the replacement commits. From that commit until the replacement
      registers, a root whose watch is requested reads `CatchingUp`, and a
      `WaitForCatchUpAsync(token)` issued then attaches to a restart-pending waiter on the root's
      runtime: the replacement instance adopts it as its own catch-up waiter, a refusal over an
      unresumable block or a lost catch-up faults it, and stop or disposal cancels it. Changes applied before that commit can be
      delivered after it and repeated by replacement catch-up. Queries can lag until the new
      watch reports `CaughtUp`. A successful manual scan whose replacement watch cannot start
      returns normally and raises `RescanRestart` once, with the start failure as its inner
      exception. Both its exception message and `RootWatchStatus.FailureMessage` identify the rescan's
      replacement and the failed watch start. The root stays `Faulted` without automatic
      recovery until a consumer starts or rescans it; stop returns that fault once as `Failed`.
      A failed automatic recovery, including its restart, reports `Recovery`.
    - **Watch metadata freshness**: reaching `CaughtUp` means replay has reached the journal position sampled when
      the watch started, not an atomic metadata snapshot of the volume. When awaiting `WaitForCatchUpAsync`, check
      that the result's `Outcome` is `RootOperationOutcome.Succeeded`.
      Row `Size` and `LastWriteTime` hold producer observations and are invalidated only by applied journal
      records for that row ([Row](index-format.md#row)). Creating, renaming or deleting a child without a parent
      journal record leaves the directory's `LastWriteTime` and `IsLastWriteTimeKnown` unchanged; stat the
      directory or rescan when the current directory time is required. Because NTFS coalesces repeated writes on
      an open handle until close, a file a writer holds open can change size and last-write time on disk with no
      further journal record until close, so a watched row and a fresh scan can each hold a different known size
      or time. An applied close invalidates only the fields affected by new data or basic-information reasons
      for that open cycle; take a fresh observation or rescan after writers close where current metadata is required.
    - **Watch request**: `RootWatchStatus.IsRequested` exposes whether the view is a key of the request map
      in the watch's `WatchRequests`, the one store of membership; each key's value is the request object its start admitted. A
      consumer start sets it before invoking the source, and it stays set when the source throws
      or when the start is refused because the block's journal cursor cannot be resumed; stop,
      disposal and the cancellation of the last pending start on a request no start has settled on clear only that
      view's request. Cancelling any other start ends only that wait with its own `OperationCanceledException`: a
      request with a sibling start pending, or on which any earlier start settled without cancelling (a failed or
      refused one included), stays, so a recovery or rescan still restarts the watch. An attempt that no pending start
      of a current request waits for when it takes the lifecycle gate ends there: it makes no source call and leaves a
      recovery pausing between scans in place. That check reads each pending start's cancellation token and its view's
      disposed flag under the state lock rather than waiting for cancellation or disposal cleanup to remove the entry.
      An attempt that got past that check runs on for the request even when
      its last caller then cancels, and supersedes recovery if it proceeds to start a watch. The scan's watch is wanted exactly
      while its request map is nonempty. A start that reaches insertion after its view was disposed fails with
      `OperationCanceledException` and records nothing. A second start joins readiness without another source call and
      adds to the request's pending starts. An attempt can be joined only until its readiness is decided: the
      state-lock section that publishes its handle, or finds a healthy watch already running, closes it to later
      starts. A start made after that watch faulted therefore runs its own attempt, even while the earlier attempt
      still delivers its state change and has not returned. A failed or refused attempt stays joinable while it delivers
      `Faulted`: a start made then returns `Failed` with that attempt's exception and makes no source call. A stop with
      other requests remaining returns immediately, consuming only its own outstanding fault. A rescan restarts only
      while any view requests the watch, so the rescan a refusal asks for restarts the refused root, and a rescan
      never starts a root nobody asked to watch. A start answering `NotApplicable`
      records no request. A restart whose rescan replaced the block with one that cannot be
      watched withdraws the request and supersedes any retained faulted watch with its failure
      message, so the root reads `NotStarted` either way. `RootWatchStatus.State` derives, in order: `Recovering`; the current instance's
      state; `Faulted` for a failed or refused start; `CatchingUp` while requested with no
      instance; otherwise `NotStarted`.
    - **Watch events**: `FileIndex.WatchChanged` delivers one `WatchChange` (`Root`, `Watch`, `Fault`) for
      every change of the root's derived `State` or `CatchUpFraction` and for every fault. `Watch` is the root's `RootWatchStatus` after
      the event, and `Fault` is the fault it reports, or null. A fault that changes the state is one event carrying
      both. A `Volume` or `Apply` fault moves the root straight to `Recovering`, a failed recovery (its scan or its
      restart) to `Faulted` with the `Recovery` fault. A finished recovery is
      `CatchingUp` when the restarted watch registers and `CaughtUp` when it catches up, so no
      consumer polls for it. These faults leave `State` as it was and are events of their own: `Subscriber`,
      `CapacityExhausted`, and a `CatchUpLost` whose retry already read `Recovering` or that reaches the limit on a root that
      already reads `Faulted`. A `CatchUpLost` that leaves `State` as it was while no view requests the watch is no event.
    - **Event version**: `RootWatchStatus.Version` is the root's event counter, shared by every view of the scan: zero
      after a fresh scan's open unless open-time scans exhausted catch-up retries (which leaves the root `Faulted` with
      version 1), and one more per event. A view that joins a scan another view opened reads the scan's counter as it
      stands, so zero at open is a fact about a fresh scan, not about each view. A sibling that requests the watch
      while an open retries a lost catch-up sees `CatchingUp`, and a subsequent proven loss can raise
      `CatchUpLost` with `Recovering` before that open returns.
    - **Event recipients**: every attached view receives every event, whether or not it requests the watch, except that
      a `Subscriber` fault reaches only the view whose `Changed` handler threw. That fault takes a version like any other event, so the other views
      read the advanced version in `Status` and see a gap in their events. Each view receives each of its events
      exactly once, in strictly increasing version order; a gap is always another view's subscriber fault.
      Outstanding faults are recorded only on the views requesting the watch, in the section that notes the event, with
      two exceptions for `Subscriber` faults. The event is announced once per watch generation per view, but every later
      throw is still recorded when the view requests the watch and holds no outstanding fault, so a request that joins a
      watch the view already threw on returns its own fault from its stop. And a stop that withdrew the last request
      still returns its own view's subscriber fault raised while the watch it retired drains, unless it already took
      one: a throw on each side of that stop is returned once and leaves none outstanding. A subscriber fault on a view
      that neither requests the watch nor waits in such a stop is an event only, so a later start and stop of that view
      never return it.
    - **Noting and delivering events**: every section that changes an
      input of `GetWatchStateLocked` or `GetCatchUpFractionLocked` (start registration, a start whose source threw or its
      caller cancelled, a refused start, catch-up, pump fault settlement, recovery revived and
      ended, lost-catch-up retry and its end, rescan commit and recovery clear, a replacement's
      refusal or failed restart, stop, disposal) calls `NoteChangeLocked` before releasing
      `StateLock`, with the fault when there is one. It rederives the state and fraction, and when either differs
      from the last noted value or a fault is reported it bumps the version and queues a view-specific event on every attached IndexView
      (`NoteSubscriberFaultLocked` queues on one). `RaiseChanges` runs after
      every such section with neither `StateLock` nor a write gate held. It holds the view's
      `DeliveryLock` (taken before `StateLock`, never under it) from taking the queue until the last
      handler returns, so events are delivered one at a time in version order, and a
      caller that finds the queue empty waits for a delivery another thread is making. A blocked handler therefore
      delays every later event of its root on that view. A raise visits the views in turn, so it also delays those events on the
      views after it until another raise or their own disposal delivers them, and with them the completion of the start, stop, rescan
      or pump that is raising. A stop, the withdrawal of a cancelled start and the
      disposal of one of several views deliver on the thread pool (`RaiseChangesOffCallerAsync`), so a stop returns its task with the request
      withdrawn while a handler is still held; a consumer can hold a fault's handler until then to prevent its recovery scan. The task of a start
      or rescan can be waiting for that handler, so request the stop without first awaiting the start or rescan. Delivery uses `Deliver`, so
      the reentrancy rules below apply, and a throwing handler is discarded without starving the others. A handler must not block waiting
      for another event of its root. A start, rescan or recovery can deliver while holding the
      lifecycle gate. A consumer that also reads `Status`, where state and version are
      read together, applies an event only when its version is larger than the last it applied,
      because its read can be newer than an event still being delivered. `Status` carries no fault, so a consumer
      handles `WatchChange.Fault` of every event, also of one whose version a read already applied. A
      readiness decision tagged with the version it read is therefore superseded by any later
      fault, which is how a consumer orders its own publication against the library's fault
      settlement without a callback under the lock. A disposal that stops the watch delivers the final change
      before its task completes, and every disposal first delivers what an earlier stop or cancelled start noted for its view; another view's disposal leaves the watch running. Delivery admission closes and
      disposal drains that view's already-entered handlers; none start after its gate closes. Status already throws then.
    - **Runtime state machine**: each FileIndex has one IndexView attached to a VolumeScan; each actual watch start creates
      a distinct `WatchInstance` with its own generation, cancellation sources, handle, pump,
      catch-up slot, armed block, fault, and `Drained` task. `Current` holds at most one instance,
      and `_retiring` holds its predecessor until teardown finishes. A pump applies a batch only
      while it is running and unfaulted. Such an instance is always the current one and its armed block the
      published one, because a commit retires it in the section that replaces the block. A fault, with its
      checkpoint report and recovery ticket, and a cleanup check the instance's identity, so a retiring pump
      cannot change its successor's block or state.
      Start linearizes when the returned handle is published and the instance becomes running;
      stop linearizes when the view leaves the request map and the instance becomes retiring; rescan
      and recovery linearize when the replacement block is committed; disposal linearizes when
      the view is marked disposed and its token is cancelled; last detach closes the scan. A rescan or recovery holds the
      lifecycle gate through production, commit-time retirement, draining, and an eligible restart.
      Cancellation/disposal checks precede retirement; a healthy current
      watch retires in the same state-lock section as block and status publication.
      An already faulted current watch stays until restart registration supersedes it. The first
      publication retires the old watch even when catch-up was lost and the scan must retry.
      Recovery is
      ticketed to the faulted instance and its block and is dropped if either is not current.
      A fault during production can recover after a failed scan; after a successful commit its
      block is stale, and even a delayed queue cannot publish `Recovering` over the replacement.
      A manual commit clears the superseded ticket and recovery state under the publication
      lock, before draining; an automatic recovery's own commit keeps its ticket and state.
      Stop during a recovery or rescan wins: it clears the request, prevents the restart, and
      reports that view's outstanding fault once as Failed. An automatic recovery, including a revived one, resolves
      the fault it recovered from when its restarted watch reaches `CaughtUp`: no view retains that fault afterwards,
      so a later stop succeeds, while a stop before then still returns it once as Failed. Outstanding faults are recorded under the state lock at
      settlement, and the fault's event is delivered outside it. Each view retains the first outstanding fault of a watch generation;
      a later generation's fault or RescanRestart replaces it. Subscriber faults stay on the throwing view, announced once per
      watch generation per view; the view records the generation it was last told of, so a running watch holds no
      reference to a view that detached. A rescan retains its retired watch's subscriber fault through draining and replacement
      startup until stop consumes it, a superseding consumer start clears it, or RescanRestart replaces it.
      A fresh consumer start supersedes a
      recovery and discards the faulted instance's outstanding fault. If a restart itself failed
      before publishing a handle in a consumer start or automatic recovery, stop clears the
      request and refused-start fault with a successful result. A manual rescan's failed restart
      retains a faulted instance with a RescanRestart copy on each requesting view, returned once by its stop as Failed.
      Last-detach disposal cancels and drains all instances and recovery work without
      throwing a watch fault. A withdrawal of the last request that leaves the scan open (a stop, a cancelled
      start, or the disposal of one of several views) supersedes a recovery and waits only for the watch's own drain: a
      recovery scan already producing is not cancelled, can still publish its block for the remaining views, and
      restarts no watch.
    - **Open and scan progress**: `OpenAsync` settles the configured root before returning the index or throwing.
      Open-time catch-up retries and the exhausted root's `Ready` unresumable block follow
      [checkpoint loss](checkpoint-loss.md). A warm adoption, the cold open's scan, a rescan and a recovery
      commit through one publish step (`PublishBlockAsync`), and the cold open, a rescan and a recovery run one
      scan operation (`RunScanOperationAsync`), so each checks closing at the commit point, raises each proven
      `CatchUpLost` while the watch is requested or when it changes the state, and ends its lost-catch-up retry on every exit. A
      rescan's or recovery's replaced block is always retired; the cold open's retry releases the lost block it
      replaces at once only while no view has returned from its open, since only then can no handle reach it.
      `FileIndexOptions.ScanProgress` samples a scan while its producer runs, then `BlockProduction`
      emits one `IndexScanPhase.Finished` sample after the producer's last sample for each
      scan, for MFT and walk producers, in opens and rescans. A scan moves through `Walking` or
      `Scanning`, then `Indexing`, then `Finished`, and never back: `ScanContext` (`ScanProgressOrder`) drops a sample
      that would return to an earlier phase or lower the count within one, so a growth retry's restarted `Scanning`
      count stays hidden until it passes what was already reported.
      Samples fan out with each receiving view's Root; diagnostics deduplicate equal sinks. The creating view supplies
      the scan's clock, directory-walk options and scan hooks. Query and disposal hooks remain per view.
      `IndexScanProgress.Outcome` is non-null only on that terminal sample: `Succeeded`,
      `Failed` or `Cancelled`. A rescan or lost-catch-up retry emits its own `Finished`.
      `Succeeded` means the scan producer finished and returned a block. The sample is reported before the block
      is committed and published, so a cancellation or failure during publication can follow a `Succeeded`
      sample and leaves the previous data in place. A caller that needs to know a scan was published reads the
      operation's `RootOperationResult` (`Outcome`, `Exception`) and the index's `Status`, not the progress outcome.
      A throwing `Finished` handler is contained
      and logged to `FileIndexOptions.Diagnostics`, never replacing the scan's result or exception.
    - **Change routing**: a batch applies once under the scan's write gate, refreshes every view binding, and captures
      the attached recipients before releasing the gate. Current or previous path containment uses
      RootPathMatcher.TryMatch, including equal paths; a block-root view receives every change. Each Entry is
      rebound to the recipient's RootBlock with its captured sequence. A move across view boundaries is Renamed on
      both views; a held-handle delete into `$Extend\$Deleted` keeps its pre-move path and emits `DeletePending` followed by `Deleted`, never `Renamed`. Neither Changed nor WatchChanged delivery requires a watch request.
    - **Growth**: a batch applies until the first record the block refuses (`JournalMutator.ApplyUntilRefusal`,
      which leaves the block's cursor on that record's USN `u`). When a larger block can hold the record, the apply
      grows the block and resumes at that record with the same `RootBlock`, and the batch ends at its own cursor as
      before. The capacities follow [Capacity](index-format.md#capacity). Under the write gate, in order:
        1. Under `StateLock`, read the production marker; when a scan is producing, park (below).
        2. Create the replacement: at `<canonical>.growing-<guid>` when this index owns the canonical slot and the
           block is the canonical file, otherwise a new private delete-on-close temp file (a private or
           cache-disabled root). Count the names the rows reference, plan the capacities from the compacted sizes,
           copy with `BlockCopier` (compacting the names when the plan says so) and build the posting base. A
           delete-on-close replacement is marked `Complete` here; a canonical one stays incomplete until step 6. The pump's stop
           token and the scan's closing token are observed between phases and every 4096 rows of the build;
           cancellation deletes the replacement and leaves the old block published at `u`, so the batch ends there
           and a later watch replays the record.
        3. Canonical slot only: rename the canonical file aside to `.retired-<guid>`, rename the replacement to the
           canonical name, and then schedule the renamed-aside file's deletion on the old mapping's release. Two
           renames, because Windows refuses to move a file over a mapped one (`BlockFileAtomicReplaceTests`). When
           the second rename fails, growth attempts to move the renamed-aside file back before anything is
           scheduled, so no deletion is left to unschedule. The published block stays mapped either way; if the
           restore itself fails with an I/O or access error and the canonical file is missing, the next open follows its cache mode. (A rescan instead schedules the
           deletion right after its rename aside and clears that schedule when its restore moves the file back.) From here only disposal
           stops the growth.
        4. Under `StateLock`: refuse when closing, then `MappedBlock.Replace` moves every view onto the replacement
           in one volatile store. One diagnostics line names the refused record, the new capacities and the bytes
           the retired mappings hold: a retired mapping stays mapped, and its file on disk, until a garbage collection
           finds no reader on it ([query lifetime](query-lifetime.md), "Block lineage").
        5. Resume the apply at the refused record; route and deliver as for any batch.
        6. A canonical replacement is flushed on a background task under an access scope, its file is committed
           (`FlushFileBuffers`), and only then is it marked `Complete`, with a flush of its header page. The access is taken before the write gate is released, so a
           disposal waits for the flush and a clean shutdown leaves a complete file. A growth that ends after the renames
           without publishing flushes and completes the file before unmapping it. A failed flush is one diagnostics line; the published block
           stays in use, and the next open may reject its file and scan again. The task holds the
           replacement's mapping, so a further growth during the flush cannot leave the finalizer thread waiting for it.
        7. Once the batch has released the write gate, the size of every mapping it retired is reported to the garbage
           collector as memory pressure, which prompts the collection that releases them: about one extra background
           collection per growth, and in the long run about one retired block retained, plus one for each distinct
           mapping a suspended reader still pins.

      The pause (steps 2 to 5) and the flush are measured by `Benchmark.exe index-growth`
      ([Measuring watch growth](index-format.md#measuring-watch-growth)).

      A successful growth raises no event and changes no status field: `Status`, `Origin`, `CacheLocation`,
      `ScanTimestamp`, `Generation` and `LiveRowCount` read the same, handles stay equal and live, and a query in flight
      finishes on the mapping it pinned. Rows keep their numbers and sequence numbers across the copy, so a directory
      view's binding resolved on the old mapping names the same row on the replacement; views are not re-resolved.
      A compacting copy renumbers names, which nothing outside the block holds, so every row reads the same name.
      A record no growth can store is flagged, skipped whole and reported on one diagnostics line, and the batch
      continues: a record or parent number above 32 bits, a region at its clamp, a record refused again by the same
      region right after its growth, or a growth that failed with an I/O error. A name region is at its clamp only when
      it cannot double and its referenced names alone leave no room after compaction. A growth I/O failure ends growing for
      the rest of that batch only: the next refusal in a later batch tries again, at most once per batch. A name
      region found at its clamp is remembered by the lineage (`LineageCapacity`) and not retried until a rescan starts
      a new lineage; a slot plan past the largest plannable slot region belongs to its record and is not remembered.
    - **Cannot grow**: the pump raises `WatchChanged` with `WatchFaultKind.CapacityExhausted` once per lineage, for
      the first skipped record, after that batch's `Changed` delivery and with no gate or lock held. The exception is
      the cause: the growth's `IOException` or `UnauthorizedAccessException`, or an `InvalidOperationException`
      naming the region and its clamp or the out-of-range record. Under `StateLock` the pump claims the lineage's
      notification and notes the event only while its watch is still the root's running watch, which
      is armed on the lineage it skipped on; a rescan that published a replacement meanwhile (for example
      while the batch's `Changed` handlers ran) retired that watch and suppresses it, and a growth, which keeps the
      lineage, does not.
      Delivery runs outside the lock, to every attached view;
      no view records it as an outstanding fault, so a stop never returns it as Failed, `IsRecovering` is false, no
      recovery starts and `State` stays as it was. `RootBlockStatus.IsCapacityExhausted` reads true. A
      direct journal apply (no pump) flags and skips without notifying, and leaves the lineage's notification for its
      watch. A rescan starts a new lineage, which can notify again.
      A process killed before step 3 leaves the old block at `u` or an earlier cursor and a `.growing-*` sibling;
      killed between the renames it leaves no canonical file, so the next open follows its cache mode; killed after them and
      before the background flush has ended, it leaves an incomplete canonical file, as a power loss there does: the next
      open rejects it as `Incomplete` and scans, or, cache-only, fails the root and leaves the file. Killed after the flush it
      leaves the replacement, from whose cursor replay is exact. The next owner sweeps both kinds of sibling
      ([block ownership](block-ownership.md)).
    - **Growth during production**: a rescan, a recovery or the open's lost-catch-up retry takes the write gate
      briefly to find the block it supersedes, rename the canonical file aside and set a `StateLock`-protected
      production marker in one step. Publication clears the marker in its commit section; a production that publishes
      nothing restores or discards its files and then clears it, without the write gate (no growth runs while it is
      set, and a scan cancelled at the publication gate must not wait for that gate). A growth that meets the marker
      delivers the changes it applied, releases the write gate and waits for the marker with its stop token; the pump
      never takes the lifecycle gate, so this cannot deadlock. When the rescan publishes, the parked pump is retired
      with the old lineage and the new watch replays from the scan's cursor: a parked record after that cursor is
      replayed, and one before it is in the state the scan read, so in that case the parked records raise no
      `Changed` event, as a rescan retiring a pump that is behind its cursor does. When the production gives up, the
      pump takes the write gate again, checks that it is still the running watch over the same lineage, and grows. A
      rescan queued behind a growth waits for the write gate and supersedes the grown block.
    - **Single writer**: every write to a published block holds the write gate or cannot run during a growth:
        - the journal apply, including the cursor, generation, delta appends, metadata and freshness updates,
          tombstones and the capacity flag of a skipped record (`ScanBlock.ApplyBatchAsync`, write gate);
        - the generation advance of a replacement at commit (`ScanBlock.AdvanceGenerationLocked`, called by `PublishBlockAsync`), which writes the unpublished
          replacement under the write gate;
        - producers, broker cursor adoption, freed-row trust and walk growth, which write only a block no
          view has yet;
        - the growth itself (write gate) and its background flush, whose one write is the complete flag, set atomically beside
          the capacity flag a skipped record sets.

      `FileIndex.ReleaseResidentPages` unlocks resident pages without changing content, and the view binding,
      deleted-child links and name ordinal lookups are managed caches, not block writes.
    - **Lock order**: the order is the lifecycle gate, then the write gate or a view's `DeliveryLock`,
      then `StateLock`. No gate is acquired while `StateLock` is held, and the write gate and a
      `DeliveryLock` are never held together. Below `StateLock` are the leaf locks of the cache
      slot's owner handle, `MappedBlock` and `VolumeArrivalSignal`.
        - The lifecycle gate is taken by `VolumeScan` for the open's settle, a rescan and close, by
          `ScanWatch` for a consumer start, and by `WatchRecovery` for each attempt. A rescan's and a
          recovery's restart run under the gate their operation already holds.
        - The write gate is taken by `VolumeScan` to attach a view, to commit and to close, and by
          `ScanBlock` to begin a production and to apply a batch.
        - `ScanContext` takes `StateLock` to read or change the view list. `WatchCatchUp` takes
          `StateLock` only to snapshot an ended watch's armed cursor before reading the live journal
          outside it, and otherwise expects `ScanWatch` to hold `StateLock`. `WatchRequests` takes no
          lock; `ScanWatch` calls it with `StateLock` held. `BlockProduction` takes none of the
          three.
      Disposal of the scan takes the lifecycle gate and then the write gate. Production holds the
      lifecycle gate; it takes the write gate only briefly before producing, to find the
      superseded block, rename the canonical file aside and set the production marker, and holds
      neither the write gate nor `StateLock` while it produces; `VolumeScan` publication takes the
      write gate and commits the block, status, and scan outcome under `StateLock`, calling
      `ScanBlock` for the block's part and `ScanWatch` to retire a healthy watch in that same
      section. After releasing both `StateLock` and the write gate, it requests stop and awaits
      `Drained` for the watch being retired or its already-retiring predecessor, holding only the
      lifecycle gate. Waiting for a task must not close a cycle with these locks: the commit clears
      the production marker before it drains the old pump, which can be parked on it; a start and a
      rescan wait for a pump while holding the lifecycle gate, so a pump never takes it and only
      starts a recovery without awaiting it; a recovery releases the gate before it waits for a
      consumer start it yields to; and close drains the watch, the recoveries and the rescans before
      it takes the gates.
      `Changed` and `WatchChanged` run with no
      write gate and no `StateLock`; pumps hold no gate when raising either. Starts, rescans and recoveries
      can raise `WatchChanged` while holding the lifecycle gate; `CatchUpLost` and `RescanRestart` always are, after
      the old pump drained.
    - **Callback reentrancy**: a `Changed` or `WatchChanged` handler runs on the root's pump (or, for a `WatchChanged` event, on whichever start, stop, rescan or recovery made it, some of which hold the lifecycle gate), so a lifecycle call that waits for the pump or lifecycle gate can deadlock. `FileIndex.Reentrancy.cs` sets one process-wide `AsyncLocal` delivery marker around every handler invocation of every index (`Deliver`, used by `RaiseChanged` and `RaiseWatchChanges`); `StartWatchingAsync`, `StopWatchingAsync`, `RescanAsync`, `DisposeAsync` and an unsettled `WaitForCatchUpAsync` check it synchronously at entry and return an already faulted task carrying `InvalidOperationException`, whichever index the call names. Scans may be independent and views may share one scan, so the check cannot be per index: a handler of index T that stopped index U while a handler of U stopped T would block both pumps. A handler of one index that triggers a handler of another stays inside a handler for the whole chain. The marker flows into awaits and work the handler starts; its `Active` flag is cleared when the invocation returns, so work queued from a handler that runs afterwards is allowed. Queries, `Status`, `QueryUsnJournalSettings` and a settled catch-up wait are never rejected. The recovery's restart and a rescan's restart use internal helpers that carry no check. Every waiter a handler can settle or cancel completes its continuations asynchronously (`RunContinuationsAsynchronously`, `AwaitQueuedAsync` for token cancellation), so a continuation never runs on the handler's stack.
      `BrokerSession.GrowUsnJournalAsync` is outside the index and is allowed from its callbacks.
