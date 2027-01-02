# Broker lifetime

- Index contracts:
    - **VolumeBroker**: `BrokerProcess` owns the control pipe of one elevated broker process and its volume channels,
      with one UAC prompt per launch; the broker exits when the control pipe closes. Nonzero request ids route concurrent `OpenChannel`,
      `QueryVolume`, and `GrowUsnJournal` replies; once its frame starts writing, an id remains
      reserved until its reply arrives or the process ends; a request cancelled before it starts
      writing sends nothing and releases its id. Opening a volume operation creates a client-owned pipe, sends its name
      on the control pipe, waits for both the host connection and `ChannelOpened`, and writes one
      request. A VolumeScan owns one channel per production and one per watch instance; an inline content read opens one channel per chunk of requests ([inline content protocol](#inline-content-protocol)); attached views share those
      operations. Each scan or watch then owns that volume channel, so closing or faulting it cancels
      only that operation. Control EOF ends the process and every channel;
      the `BrokerProcess.Ended` task completes with the reason, and pending work fails with
      `BrokerChannelLostException`. The host admits concurrent scans under one processor-sized
      parse-thread budget and rebalances each `ParseThreadAllowance` when scans enter or leave;
      native parsing reads the allowance at each chunk. See [scan protocol](#scan-protocol)
      for block production and catch-up frames.
      One dedicated background thread visits every pipe every five seconds. An idle control pipe,
      a watch waiting on its volume, a queued scan, and a processing operation that has reported
      progress less than 30 seconds ago receive `Heartbeat`. This includes a `Processing` step
      that reports progress without writing an operation frame, such as bounded catch-up after
      `ScanReady`, posting build or block flush. A frame write restarts the processing progress clock when it starts and again when it completes; heartbeats do not reset it: at or
      beyond `ProcessingLimit` (30 seconds) without progress, the pipe writes `Stalled` and its
      channel is cancelled. A pipe that wrote an operation frame since the previous visit skips
      that visit. A pipe with a frame write in flight is also skipped, so it cannot delay other
      pipes; the client's 30-second no-frame limit then closes that pipe. Any frame resets the
      client limit. Both limits allow for a suspended machine ([sleep and resume](#sleep-and-resume)). EOF, write/read failure, silence, `Stalled`, and invalid frames surface as
      `IOException`, not root-reported errors. A slow scan or watch reader holds back only
      its own channel. See [session ownership](#session-ownership) for the public lifetime.
      `BrokerMftBlockProducer` checks the published cursors and transfers the final block
      to the index for validation, while `BrokerIndexWatchSource` opens one
      channel per volume watch. `BrokerLauncher` relaunches the executable in `--broker` mode and `ElevatedEntryPoint` dispatches it.
      `BrokerDiagnostics` writes through a bounded background queue and filters the two diagnostic
      logs from journal batches unless `MFTLIB_BROKER_DIAG_INCLUDE_SELF=1` opts in.

## Timing policy

`BrokerLiveness` is the single home of broker timing defaults and diagnostic seconds
formatting (`BrokerLiveness.FormatSeconds`):

- `HeartbeatInterval` (5 seconds): host heartbeat and processing-progress visit interval.
- `ProcessingLimit` (30 seconds): maximum host processing time without progress before
  the pipe writes `Stalled` and cancels the operation.
- `StallLimit` (30 seconds): maximum client wait between incoming frames on the control
  pipe or a volume channel.
- `LateCheckTolerance` (1 second): how late a liveness check may run before it counts as late.
- `ResumeGrace` (10 seconds, two heartbeat intervals): time given to the peer after a late
  check. A visit skips a pipe that wrote since the previous one, so one interval is not enough.
- `ControlReplyTimeout` (30 seconds): client wait for a control request write, a control
  reply, or the host's channel pipe connection after `ChannelOpened`.
- `ControlClosedGracePeriod` (5 seconds): host drain grace period for in-flight channel
  tasks after the control pipe closes.
- `ChannelConnectTimeout` (30 seconds): host wait for a newly opened channel pipe to
  connect.
- `FirstRequestTimeout` (30 seconds): host wait for a connected channel pipe's opening
  request frame.
- `DefaultConnectTimeout` (30 seconds): default client wait for an elevated broker
  process to connect back to the caller's control pipe during launch.
- `ElevatedConnectTimeout` (30 seconds): default wait in the elevated `--broker` child
  for the caller's control pipe and each volume pipe.
- `DiagnosticsFlushTimeout` (2 seconds): elevated `--broker` exit wait for diagnostic
  log flushing.
- `ProgressThrottleInterval` (250 milliseconds): minimum interval between regular `ScanProgress` frames of one phase during a root block scan, and between intermediate `WatchCatchUpProgress` frames on one watch.
  The pump flushes its newest held sample before the first frame of a new phase or on normal completion, even inside that interval.

## Sleep and resume

A .NET timer does not count the time the machine sleeps; the elapsed time compared with a
limit (`TimeProvider.GetElapsedTime`) does. So after a sleep a limit reads as passed before
the peer has run at all. Both ends therefore claim nothing from a late check: one that runs more
than `LateCheckTolerance` after it was scheduled.

- Client: a late stall check re-arms for at least `ResumeGrace`. A frame inside it settles the
  read; silence through it is a stall.
- Host: a late heartbeat visit starts `ResumeGrace`, during which a `Processing` pipe past
  `ProcessingLimit` heartbeats instead of writing `Stalled`. Progress published inside it restarts
  the clock as usual; no progress through it is a stall.

A genuine stall is therefore claimed within its limit plus at most one `ResumeGrace`. A check that
is late again, as when the machine sleeps during the grace, starts another. Both ends measure on
their injected `TimeProvider`'s timestamps, so a wall-clock step does not move a limit.

## Session ownership

`BrokerSession` owns one `BrokerProcess` for a consumer session. Construction launches
nothing. The first scan, watch or `GrowUsnJournalAsync` launches the broker; concurrent
first uses share that launch. A caller's cancellation ends only its wait, never the
launch or another caller's wait. Only disposal cancels the launch.

A declined UAC prompt throws `InvalidOperationException`, and a connection timeout
throws `TimeoutException`, for callers waiting on that attempt. Failed launches are
not cached: the next use launches again and raises `Connecting` again, including a
rescan after a declined prompt.

The unelevated client creates every pipe server (the control pipe and each volume pipe) with a DACL that grants only its own user SID, single instance. The elevated broker connects as the client end with `TokenImpersonationLevel.Identification`, so a server cannot impersonate the elevated token, and after each connect refuses the pipe (`UnauthorizedAccessException`; the control pipe ends the broker with exit code 1) unless its DACL names only the broker's own user SID. `PipeOptions.CurrentUserOnly` is not used on the broker's ends: .NET compares the pipe owner with the token's owner SID, which is Administrators in an elevated token, so it would refuse the unelevated user's pipe. The broker waits 30 seconds, on its runner's clock, for the control pipe and for each volume pipe (`TimeoutException` for a volume); with no server the broker exits with code 1 instead of hanging elevated. The client does not compare the connecting process id with the launched process, which would change the public launch delegate.

The launch runs on the thread pool, never the caller's thread or synchronization
context, so the blocking UAC prompt does not block a UI caller. Disposal is checked
before and after `Connecting`: if it overtakes the launch before the launcher runs,
including when a `Connecting` subscriber disposes the session, the launcher never
runs and its callers receive `OperationCanceledException`.

`Connecting` and `Connected` run on the launching thread-pool thread outside every
session gate; subscribers may call any member. A throwing subscriber does not prevent
the others from running, and its exception reaches callers waiting on that attempt.
A throwing `Connecting` subscriber fails the attempt before anything launches. A
throwing `Connected` subscriber fails the attempt after the process exists: the
session retains and owns that process, and the next use returns it.

`Ended` is a `Task<string>` that completes once, shortly after the launched process
ends, with the reason (control pipe lost or broker exited). It never faults or
completes at disposal: a session that never launched, or is disposed while its
process is alive, never completes it. A process end completed before disposal is
still published. Read `Ended.IsCompleted` for a flag. Continuations run asynchronously,
outside session gates, and may call any member, including `DisposeAsync`.

A session whose process ended stays ended: `CreateIndexSource` and
`GrowUsnJournalAsync` report `InvalidOperationException` naming the reason.
It never relaunches behind indexes referencing the dead process.
Close those indexes, dispose the session, then create a new session and new indexes.
`DisposeAsync` is idempotent. It cancels and awaits an in-flight launch, reclaims and
disposes a process arriving after disposal began, then disposes the owned process.
After disposal, `CreateIndexSource` throws `ObjectDisposedException`, and awaiting
`GrowUsnJournalAsync` can throw the same exception. `Ended` stays readable.
`CreateIndexSource` never launches the broker.

When a scan or watch start through an existing source tries to connect to the disposed
session, the connection fails with `ObjectDisposedException`. A failed scan records
`RootFailureKind.ProducerFailed` in the index status. `RescanAsync` also returns
`RootOperationOutcome.Failed`, with the connection exception as the inner exception of
`RootOperationResult.Exception`. `StartWatchingAsync` returns
`RootOperationOutcome.Failed` with the connection exception in `RootOperationResult.Exception`.

## Scan protocol

The producer queries MFT sizing, creates the client-owned block section with no link region and opens
a scan channel. The host captures the journal cursor, opens the section, validates
a private copy of its header against the mapped length and fails the request with
an `Error` frame when the layout disagrees ([MFT blocks](index-format.md#mft-blocks)
lists the checks), scans MFT record rows into the shared block using only that copy's
geometry, preflights the accepted links and restores names at the armed position. It sends the final link capacity and
bounded link batches, flushes the base block, then reads the journal from the armed cursor
to the catch-up target in bounded chunks, retaining none of those entries. The client adopts base cursors, extends its own mapping once,
writes link rows, builds postings and completes the block before returning from `ScanReady` handling.
The host reports successful catch-up or a proven catch-up loss. [Checkpoint loss](checkpoint-loss.md)
defines proof and recovery; [scan sizing](broker-scan-tuning.md#sizing-the-block)
defines the volume query and capacity planning.

Before postings, `ScanWindow` reads bounded journal chunks to a fixed tip. For each scanned file
with a hard-link change, a rename among multiple names, or any change and a name in an extension,
it uses the scan handle to ask `FSCTL_QUERY_FILE_LAYOUT` for every non-DOS name and the last USN.
The same internal read returns the logical EOF of the unnamed `$DATA` stream, which name restoration
does not consume. It requests streams including those with no clusters allocated and skips extent maps.
An empty stream has size zero; directories and files without an unnamed `$DATA` stream have no size.
The scan checks the full file reference, grows the buffer from 64 KiB up to 1 MiB, and reads through that USN, even
past the fixed tip. A layout for another record number fails the scan. The same record number with
another sequence, no file entry, no name entries and DOS-only names all leave the requested file
without a usable answer. As for file-not-found or end-of-enumeration, the host reads to a tip taken
after the query and requires a delete of the exact requested incarnation before undoing from that
delete. A truncated or overlapping layout, or names without a usable USN, fail the scan. The error
identifies the reference, any different returned reference and the failed check.
`ScanWindowUndo` restores the names at the armed position. A contradiction gets one fresh query;
a second fails the scan. A directory deletion in the window can establish a historical parent
for a link moved out of that directory before the scan saw it. The host reports processing progress per read and file, with the same
channel, parse registration and cancellation token as the scan. Direct and dump scans skip this step.

All answers are resolved before changing rows. A failed read or query with independently proven
checkpoint loss leaves the scanned snapshot intact and sends `ScanReady` then `CatchUpLost`.
Otherwise the operation fails with `Error`. The watch replays from the armed cursor.

The catch-up target is the journal's tip, queried once by the host after `ScanReady` and never moved. Changes
that arrive while catch-up reads belong to the watch, so a busy volume cannot hold a finished scan open.
The cursor is armed before the scan and the target is queried after it, so every change the scan
could have missed lies between them. Catch-up applies nothing: success means the journal held the armed cursor
when catch-up began reading, and the first read runs even when the target equals the armed cursor because it is
that proof. A later trim that overtakes catch-up's own position fails its next read; one that passes only the
armed cursor is reported by the watch. The watch
starts from the armed cursor in the block header, never from the target, so it delivers a change on either
side of the target once. The target stays on the host and no frame carries it. A target query that fails is a
failed catch-up, classified like a failed read. `CaughtUp` and `WaitForCatchUpAsync` are unrelated to this
target: they follow the tip the host queries when the watch starts.

The broker-internal scan result carries the client-completed block, independently received armed cursor and optional `CatchUpLoss`. The producer checks the published cursors against the block's bounds and the journal position against the armed cursor. A name-capacity retry runs the shared validator before discarding its candidate; the index runs that validator on the final block before adoption. Both paths check row count, header validity, producer kind, cache tag and scan shape. Rejection closes and deletes the block under the caller's ownership, so a later open cannot warm-start it. A link-capacity refusal after the accepted preflight is an internal error, not a retry. The index-facing result carries the block, skipped record count and optional loss; the header supplies the durable cursor used to start watching.

`RootStatus` exposes the block's row and skipped counts and, after proven loss, `RootWatchStatus.CheckpointLoss`. Proven loss still returns the completed block. `BrokerScanResult` carries the block, skipped record count, armed cursor and proven catch-up loss; row count and name-pool size are in the header. The section writer returns row count, name-pool usage and skipped record count; capacity exhaustion is read from the block header. The watch replays the scan window and anything after it, provided those entries are still retained when watching starts. A loss after scanning is reported by the watch.

Frames begin with `Cursor`, then `LinkCapacity` (final capacity `u32`), `LinkBatch` and `ScanProgress` may interleave while the independent progress pump runs. `ScanReady` carries the skipped record count and triggers the client-local `Indexing` sample and actual posting build. The client finishes that work before returning from ready handling. A discarded attempt emits no `Indexing`; a successful attempt emits it even when row exhaustion or a region limit prevents a retry, so the sample signals client posting construction, not that the block is adopted. One terminal frame follows: payload-free `ScanCompleted` for successful catch-up or `CatchUpLost` with the journal facts of proven loss. Each batch is at most 1 MiB before framing and carries a count followed by record number `u32`, parent record number `u32`, sequence number `u16` and a length-prefixed UTF-16 name for each link. Catch-up entries stay on the host. `Error` replaces any of these frames, including an unproven catch-up failure. Capacity or batch loss, cancellation and extension failure discard the incomplete block; name-entry or name-pool exhaustion retains the existing rescan retry.

When postings will be built, `ScanReady` triggers the client to emit `Indexing` immediately before building them. The host's own earlier progress sample is not forwarded as the client-local signal. The host flushes its base block,
disposes its older, smaller view and releases its parse registration before `ScanReady`. The client has already extended
its mapping while that older view was open and written every link batch; on `ScanReady` it builds postings, completes the block and returns from ready handling.
It then releases the section name and waits for catch-up, the terminal frame and channel EOF before returning the block.
A cached block (`ArmAndScan` delete-on-close byte 0) is explicitly flushed by the host and left incomplete.
The host opened the section by name and has no handle to the file, so it cannot extend or commit it. The client holds the file
through its mapping owner, including while the broker's older view is open: on `ScanReady` it commits the file with
`FlushFileBuffers`, sets the complete flag and flushes the header page ([index format](index-format.md)). It then closes only
the named section handle, not the backing file. The mapped block retains its backing file through the watch's boot and
clean-close commits. The host's catch-up runs meanwhile. A client killed or a power loss before the flag is written leaves
an incomplete file, which the next open rejects and scans again; a failed extend or commit fails the scan. An uncached block
(byte 1) is never read back from disk, so the client marks it complete without a file flush. A writable
`MemoryMappedViewAccessor.Dispose` flushes the whole view synchronously, so
`BlockFile.Dispose` disposes the view handle alone for a delete-on-close block, in
the broker and in process, and the lazy writer owns the dirty pages. Completion
measurements must include client posting construction and that disposal.
Temporary timing instrumentation must not throw into either endpoint's scan path;
a process-local lock does not serialize two processes appending to the same file.

`ScanProgress` carries a `BlockWriteProgress`: a 32-bit phase (Scanning = 0, Indexing = 1), the signed 64-bit records processed, and the nullable signed 64-bit expected total (a presence byte followed by an 8-byte signed integer). A `Scanning` sample counts the records the native parse has processed, which never decreases, out of the volume's MFT slot count; the `Indexing` sample carries zero and no total. The length field is 22 (kind plus payload), for 26 bytes including the four-byte prefix. The channel identifies the volume. Watchdog progress and progress throttling use their own clocks.

The frame length limit is 16 MiB, checked before sending and before allocating a
received frame. Every frame kind must consume its declared payload completely; any
unconsumed bytes inside a frame's declared payload fail decoding with
`InvalidDataException`, including for payload-free frames, while bytes after the
declared frame length belong to subsequent frames in a combined input. A native-source watch `JournalBatch` is one 64 KiB journal read of entries ([watch protocol](#watch-protocol));
`Error` and `Stalled` text is truncated to 32,768 UTF-16 units. An oversized journal
batch fails that watch with `Error`, like any source failure.

`ArmAndScan` encodes the section name, then a 1-byte include-freed flag (0 or 1), then a 1-byte delete-on-close flag (0 or 1) that is the client block's mode, then the 8-byte expected volume serial: the serial the client stamped on its block. The host checks it on the volume handle the scan parses (the same guard a direct scan and an inline content read use, `LiveVolumeAccess.RequireVolumeSerial`) before it accepts a row, and a mismatch fails the scan with an `Error` frame.
The section name must match `mftlib-block-<root>-` followed by 32 ASCII hex digits
(`0-9`, `a-f`, `A-F`) for the scan channel's volume letter (47 UTF-16 units); any other
section name, truncated fields, invalid flags and trailing data are malformed requests
and write an `Error` frame on the scan channel before the host touches the volume or
opens the named section.
A read failure on a channel's first request (a broken pipe, as opposed to a malformed request or a timeout) means that channel's client is gone: the host records a diagnostics line, closes the channel without a reply and leaves every other channel and the session untouched.

## Inline content protocol

`BrokerInlineContentReader` is the broker source's `IInlineContentReader`, so `FileIndex.ReadInlineContentAsync` on a
broker-backed index reads through the broker instead of answering `NotApplicable`. The host side is the existing
`IVolumeAccess.ReadInlineContent` over `NativeMftRecordReader` on the elevated volume handle; nothing is parsed, so a
read takes no part in the parse-thread budget.

The client splits the ascending requests into chunks of at most `BrokerProtocol.MaximumInlineContentRequestsPerFrame`
requests, one channel per chunk, run one after another in request order so the caller's sink is called serially. A
request is 10 bytes on the wire (record number `i64`, sequence number `u16`); its zero-based place in the frame's array
is its request index, so the limit is `floor((16 MiB - 1 kind byte - 8 volume-serial bytes - 4 count bytes) / 10) =
1,677,720` requests, and a chunk of exactly that many is a frame of 16,777,213 bytes (16,777,217 with its length
prefix; one more request would declare 16,777,223). A read of fewer requests is one chunk and one channel. No request,
no channel. The requests carry no caller position: only the index plan of `FileIndex.ReadInlineContentAsync` maps a
request to the caller's entry.

Frames: the client writes one `ReadInlineContent` (kind 19: expected volume serial `u64`, count `i32`, then the requests).
The host opens the volume and verifies that handle's serial against the indexed block's serial before reading any record
of the chunk: a failed open or a serial mismatch is an `Error` before that chunk's first batch. On the first chunk the
caller's handler has then not been called; a later chunk opens and checks on its own channel after the earlier chunks'
answers were delivered, so its refusal fails the read after those answers. A record whose own read fails after the open
is an `Unreadable` answer in a batch.
The host answers with zero
or more `InlineContentBatch` (kind 20: count `i32` then per answer the request index within the chunk `i32`, outcome
byte, content length `i32`
and the content bytes; the length is zero unless the outcome is `Returned`) and then one payload-free
`InlineContentCompleted` (kind 21), after which it closes the channel. `Error` replaces any of these and fails the read
with the host's message. The host flushes a batch before the next answer would push its encoded answers (9 fixed bytes plus content each, not
counting the four-byte count) past 1 MiB, far under the 16 MiB frame limit because an answer is at most one MFT
record. The request payload is validated on decode: a negative record
number or a record number below its predecessor is a malformed request and the host writes `Error` before it reads
anything.

A native call answers nothing until it returns, so `ReadMftInlineContent` returns after at most one group read (one
read of at most 8 MiB inside one `$MFT` run) plus at most 256 single-record rereads of records a short or failed group
read did not deliver (`kMaximumRereadsPerCall`), and the host publishes progress for every answer that call produced. Every
completed group read is therefore a chance to publish progress, whatever the layout: a fragmented `$MFT` splits groups at
run boundaries into more calls, never into a longer one. A group that failed, or came up short, with more records than
the reread limit is answered across several calls: the call that hit the limit reports a salvage cursor (the end of that
group's requests) and the next call, handed the cursor back, skips the group read and rereads the following records on
their own, so no call repeats the failed group read. A call answers the requests that need no read on its way to its
one group read, each with at most one binary search of the runs and no I/O ([run lookup](architecture.md)).
The read runs on a thread-pool thread and queues each full batch behind four credits, so a slow client holds back only
its own read; a failed pipe write cancels the read. The channel publishes `Processing` before it opens the volume (the
open can spend time in layout discovery before any read) and for every answer, including answers still buffered in a
partial batch, and every batch write restarts the processing progress clock. The deadline is the channel's no-progress
watchdog, not a timer on one read: at a watchdog visit, a channel that has published no progress for 30 seconds is
stalled, whether the time went to the open, one slow read, or anything else, and a visit is deferred while a write is
in flight. A read that keeps answering is not stalled by the watchdog, except that a read held back by a slow client waits
only behind an in-flight write, which defers the visit; heartbeats do not reset the clock.

The client checks every answer against one zeroed bitset and remaining count per chunk: a request index outside
`0 <= index < chunk length`, an index already answered, a frame other than a batch or completion, a completion with
requests still unanswered, and an EOF before the completion (even with every index answered) are each a
`BrokerChannelLostException`. Answers may arrive in any order; each valid one reaches the sink as the chunk's start plus
its index, so an answer earlier in the same batch than a failing one has already been delivered. After the completion
the client requires the channel's clean close, skipping heartbeats; only the client's own disposal of the channel
while it waits for that close also ends the read normally. Cancelling the caller's token, or an exception the sink throws, disposes the channel; the
host reads EOF and cancels its read quietly, with no terminal frame, and no other channel or the control pipe is
touched. A host `Error` frame on one volume faults only that read with `InvalidOperationException` carrying the host's text;
a `Stalled` frame (no progress for 30 seconds) faults it with `BrokerChannelLostException` carrying the host's message.
Control EOF still ends every channel with `BrokerChannelLostException`.

## Watch protocol

A `JournalBatch` (kind 15) carries the cursor after the batch (journal identifier `u64`, next USN `i64`), the entry
count `i32` and the entries. Hard-link records carry the affected name and parent. The index
applies the [link rules](index-format.md#journal-rules-for-link-rows) without a volume lookup.

A `WatchCatchUpProgress` (kind 22) carries one little-endian binary64 fraction, finite and in `[0, 1]`.
The host compares each yielded batch's next USN to the armed cursor and the fixed tip queried at `StartWatch`,
all in the same journal generation with a positive replay span. Samples follow their `JournalBatch`, if there
is one. A batch emptied by diagnostics filtering still supplies its cursor; an empty native read that
the journal source never yields supplies none. The first advancing sample is immediate and intermediate
samples increase at most once per `ProgressThrottleInterval` on the host's monotonic clock. A successful
nonempty replay sends `1.0` before `CaughtUp`, bypassing the throttle. Empty and sentinel starts send
`CaughtUp` immediately without a sample. Heartbeats never send samples or count as processing progress.

## Control requests

`OpenChannel`, `QueryVolume`, and `GrowUsnJournal` carry the request id followed by one uppercase ASCII drive character in two little-endian UTF-16 bytes, without a string-length prefix. `OpenChannel` then carries the length-prefixed pipe name, which must match `mft-` followed by 8 ASCII Base64Url characters (`0-9`, `a-z`, `A-Z`, `-`, `_`, 12 UTF-16 units); `GrowUsnJournal` then carries the two signed 64-bit sizes (`maximumSize`, `allocationDelta`) followed by a 1-byte `allowAboveMaximumRecommendedSize` flag (`0` or `1`), and `UsnJournalGrowthResult` replies with the request id, a 1-byte `UsnJournalGrowthOutcome` (`0`..`5`), and four signed 64-bit sizes (`requestedMaximumSize`, `maximumRecommendedSize`, `maximumSize`, `allocationDelta`). Invalid or noncanonical drive characters, unknown boolean or outcome bytes, truncated fields, and trailing request payload bytes are malformed control frames and end the session before a volume source or channel connector runs; an `OpenChannel` pipe name that fails the `mft-<8 Base64Url>` check replies with a request-id-correlated `Error` frame on the control pipe without connecting to the named pipe while the control session continues. Application character inputs normalize through `VolumeKey` before encoding. Progress frames inherit identity from their channel.

`BrokerSession.GrowUsnJournalAsync` is a control request, like the internal volume
query. `UsnJournalSettings.QueryMaximumRecommendedSize(volume)` queries the recommended cap
(the smaller of 4 GiB and 5% of the volume's total size, rounded down to a multiple of 1 MiB) without elevation through
`GetDiskSpaceInformationW` (`ActualTotalAllocationUnits * SectorsPerAllocationUnit *
BytesPerSector`), and `GrowUsnJournalAsync` evaluates the same policy at request time.
It grows a journal in place and never shrinks it: without `allowAboveMaximumRecommendedSize`,
a requested maximum above the cap is clamped to `MaximumRecommendedSize` and reported as
`UsnJournalGrowthOutcome.GrewClampedToMaximumRecommended`; with
`allowAboveMaximumRecommendedSize: true`, a request above the cap is applied in full and
reported as `UsnJournalGrowthOutcome.GrewAboveMaximumRecommendedByOverride`; a request at or
below the cap reports `UsnJournalGrowthOutcome.GrewAsRequested`. The size asked of Windows is the
target (after any clamp) rounded up to a multiple of 1 MiB, which never passes the cap; a size with
no such multiple inside a signed 64-bit value is refused. After `FSCTL_CREATE_USN_JOURNAL`
succeeds, the volume's journal settings are read back; if the read-back `MaximumSize` is not
greater than the pre-call `MaximumSize`, the reply reports `UsnJournalGrowthOutcome.Unchanged`;
if it is greater but below the size asked of Windows, the reply reports
`UsnJournalGrowthOutcome.GrewLessThanRequested`, whichever of the three grew outcomes above
would otherwise apply. Both carry the settings the volume kept, and the reply's
`RequestedMaximumSize` stays what the caller asked for, unaligned. When the effective
target maximum is already at or below the current `MaximumSize`, no
`FSCTL_CREATE_USN_JOURNAL` request is sent and the reply reports
`UsnJournalGrowthOutcome.AlreadyAtOrAboveTarget` with the current settings. Nonpositive
sizes and Windows failures reply with a request-id-correlated `Error` frame and leave
the broker session alive.

Cancellation before a request starts writing sends nothing. Once writing begins,
the process completes the frame to avoid corrupting the control stream with a
partial request. A cancelled caller stops waiting and the eventual reply is
discarded. A control write failure ends the process. A reply timeout throws
`TimeoutException` without reusing the request identifier.

## Diagnostics configuration

Each broker scan that reaches the section writer logs one `Scan layouts` line, even on failure.
It counts logical layout queries (one contradiction retry is a new query, buffer growth is not),
answers, failures and missing answers by reason: `FileNotFound`, `EndOfFile`, `NoEntry`,
`ReusedRecord`, `NoNames` and `DosOnly`. No file names are logged by this summary.

After early child dispatch, clients call `BrokerDiagnostics.Enable(role, logDirectory)`
with an application-owned directory they create themselves. Environment-only opt-in
(`MFTLIB_BROKER_DIAG=1`) uses the OS temp directory and the `client` role. Each client role
appends to its own `broker-diagnostics.<role>.log`. Roles are nonempty ASCII letters,
digits, dash and underscore only; invalid roles throw `ArgumentException` at `Enable`.
Drop notices distinguish `queue full` from `append failed`, including the latest append
exception's type and message; failed notices retain the counts until recovery.
The launcher forwards the resolved
absolute log path as quoted `--diag-log` alongside `--diag`. Child dispatch derives its
directory from that path, enables the broker role, and supplies the client path to
journal self-filtering before invoking the runner. The path must already be normalized,
fully qualified, and named `broker-diagnostics.<role>.log` with the same role validation.
On Windows the path must be rooted on a drive letter, as `X:\` or `\\?\X:\`; the device namespace (`\\.\`),
UNC, `\\?\UNC`, `\\?\GLOBALROOT`, `\\?\Volume{guid}`, `\??\` and forward-slash spellings are refused,
and that root check runs before any file-system call. The client applies the same root check
before creating the control pipe or launching, and throws an `InvalidOperationException` that names the fix, so no prompt appears.
The dispatched broker exclusively creates `broker-diagnostics.broker.log` in that directory on its first queued write and retains the handle through the diagnostic drain. It refuses any pre-existing output file, hardlink, symbolic link or directory, without changing that object. A reparse-point check precedes atomic exclusive creation; exclusivity is what prevents a check/open race. Creation and write failures drop diagnostics through the existing append-failure accounting and do not stop the broker session. The elevated process never deletes or rotates an occupied log. To capture another session, stop the previous broker and archive or remove its log from the unelevated application or shell before launching again. Concurrent sessions need separate capture directories if both broker logs are required. The forwarded client log may already exist. Missing or valueless paths,
directory-only arguments (including an existing directory named `broker-diagnostics.ui.log`),
different file names, `.` or `..` components, invalid characters,
and reserved device directory names in the ordinary Windows namespace are handled broker launches that exit with
code 1 without serving a session or falling through to application startup. Without `--diag`, dispatch ignores
the diagnostics arguments and does not configure diagnostics. Extended-length Windows paths
allow literal reserved device directory names while retaining the component checks.

Diagnostics are best effort and disabled by default. Queued disk writes do not
block channels. Each line carries `control` or the complete client-created volume pipe name,
shared by both endpoints. Applications
with an opt-in switch honor either it or `MFTLIB_BROKER_DIAG=1` by enabling diagnostics
after child dispatch. The broker relies on the forwarded command line, not inherited
environment or application configuration before dispatch. Set
`MFTLIB_BROKER_DIAG_INCLUDE_SELF=1` before launch to retain the diagnostic logs' own
journal entries while debugging diagnostics.

The background diagnostics channel holds up to 8192 queued lines. Admission does
not wait for disk I/O: a full queue refuses the line and counts a queue drop. A
completed writer also refuses new records while draining accepted records.
Flush snapshots accepted lines and waits until each has been appended or handled
as an append failure; refused lines do not extend that target. Drop notices are
best effort, emitted before a later append, and retain queue and append-failure
counts if the notice itself fails. Broker session exit, including a faulted session, completes diagnostic admission and waits for accepted records and sink closure for at most two seconds on the runner's clock. Flush during a session is nonterminal and waits only for its accepted-record snapshot. Filesystem work, including sink closure, stays on the background drain.

Each watch filters the broker and client diagnostics paths by full file reference
(record number and sequence number), scoped to the watched root. Paths are
resolved again on every batch so newly created or replaced logs become filtered;
prior references remain tracked for renamed logs. A filtered-empty batch emits
no JournalBatch, but its cursor still advances the CaughtUp decision.
