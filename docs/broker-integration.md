# Integrating the elevated broker

Master File Table (MFT) and USN journal access require an Administrator volume
handle. `BrokerSession` lets a desktop or CLI application keep its main process
non-elevated while one elevated child performs raw-volume work for the consumer
session.

Use the broker when your application:

- has a UI or other code that should not run as Administrator;
- opens a `FileIndex` over MFT-backed volumes;
- scans, watches, or rescans several volumes after one UAC prompt; or
- needs scan and watch failures isolated to the root that produced them.

For a short tool that already runs elevated, use `MftIndexSources.FromLocalVolumes`.

This walkthrough wires the consumer application. [Broker lifetime](broker-lifetime.md)
defines process/channel isolation, heartbeats and stall handling. Use
[Testing your integration](broker-testing.md) for the in-process test harness.

## 1. Dispatch broker mode before normal startup

The launched executable must recognize MFTLib's broker mode before initializing
the normal application. Put this at the beginning of `Program.cs`:

```csharp
using MFTLib;

if (ElevatedEntryPoint.RunBrokerIfRequested(Environment.GetCommandLineArgs()))
{
    return;
}

// Normal application startup follows.
```

Run the compiled app host (`MyApp.exe`), not `dotnet MyApp.dll`.
The session relaunches the current executable, so the current process must
be the application executable that contains this dispatch code.

## 2. Launch and own one broker with BrokerSession

Create one `BrokerSession` for the lifetime of the indexes that use it. It owns the elevated
process: it launches the broker on first use, reports its end and disposes it.

```csharp
await using var session = new BrokerSession();

session.Connecting += () => ShowStatus("Requesting elevation...");
session.Connected += () => ShowStatus("Elevated broker connected.");

_ = session.Ended.ContinueWith(
    ended => Console.Error.WriteLine($"MFT broker ended: {ended.Result}"),
    TaskScheduler.Default);
```

`new BrokerSession()` relaunches the executable and waits up to 30 seconds for the
elevated child to connect. `new BrokerSession(launchBroker, connectTimeout)` takes the launch
callback (it receives the broker command line and returns false when the UAC prompt was declined)
and optionally a different connection timeout. Nothing launches at construction: the first scan,
watch or `GrowUsnJournalAsync` starts the launch, so the UAC prompt appears when the broker is
first needed.

See [session ownership](broker-lifetime.md#session-ownership) for shared launch,
cancellation, subscriber exceptions, `Ended` and disposal rules.

`BrokerSession.GrowUsnJournalAsync(loss.Volume, target, cancellationToken, allowAboveMaximumRecommendedSize)`
launches the broker if no use has yet, grows the journal (clamping to
`UsnJournalSettings.QueryMaximumRecommendedSize(loss.Volume)` unless
`allowAboveMaximumRecommendedSize` is true), and returns a `UsnJournalGrowthResult` with the
classified `UsnJournalGrowthOutcome` (`GrewAsRequested`, `GrewClampedToMaximumRecommended`,
`GrewAboveMaximumRecommendedByOverride`, `GrewLessThanRequested` when the read-back maximum
increased but stayed below the size asked of Windows, `AlreadyAtOrAboveTarget`, or `Unchanged`
when the read-back maximum did not increase), the requested and maximum recommended sizes, and
the settings read back from the volume. The size asked of Windows is the target rounded up to a
multiple of 1 MiB. `target` is a `UsnJournalSettings` carrying the
requested maximum size and allocation delta.

A consumer that uses the broker creates its index source through `BrokerSession.CreateIndexSource(scanOptions)`.
Application code owns a `BrokerSession`; test sessions use
`BrokerTestHarness.CreateSession` with an `InProcessBrokerHandle` launch callback.

## 3. Build FileIndex over the broker

`BrokerSession.CreateIndexSource()` adapts broker scans to `FileIndex`. Its watch source
uses the same session and opens a separate broker channel for every volume watch.

Given a `RootKey` named `root` (for example `new VolumeKey('C')`) and an application-owned
cache directory named `cacheDirectory`:

```csharp
using MFTLib;
using MFTLib.Index;

var options = new FileIndexOptions
{
    Root = root,
    CacheDirectory = cacheDirectory,
    MftSource = session.CreateIndexSource()
};

await using var index = await FileIndex.OpenAsync(options, cancellationToken);
```

When indexing several roots, call `CreateIndexSource()` once, open one `FileIndex` per root over that
shared `MftIndexSource` instance, and construct a `FileIndexSet` over those open indexes for
cross-root queries (`Find`, `Search`, `Enumerate`, `EnumerateRows`).

Choose and prepare the directory using [block ownership](block-ownership.md#preparing-the-cache-directory).
Tests use [owned temporary cache and isolated journal state](broker-testing.md#isolate-cache-and-journal-state).

`BrokerSession.CreateIndexSource()` returns the `MftIndexSource` that
`FileIndexOptions.MftSource` takes. The source carries both halves of the
connection: the block producer for cold opens and rescans, and the watch
source, implemented by an internal MFTLib type. Each root watch start
connects through the session, opens the volume's pipe, writes its watch
request, and returns the root's running watch. The watch source, the root
watch handle and the block producer are internal to MFTLib; a consumer holds
only the opaque `MftIndexSource`.

A process with no MFT source leaves `FileIndexOptions.MftSource` null. For an otherwise MFT-eligible root, with
`ProducerSelection.Automatic` an open that needs a scan walks the directory tree and reports `RootStatus.MftUnavailable`
of `NoMftSource`. With `MftOnly`, and for a rescan that needs the source, the root fails with kind
`RootFailureKind.MftUnavailable` and reason `NoMftSource`
and its library message is `Volume {volume}: no MFT source is available to scan this volume.`
The application maps the kind to its own display text using its known context.
A root the volume itself rules out (a platform without an MFT, a non-local volume, a volume that is not ready or
not NTFS) reports that earlier volume reason instead, under `Automatic` and under `MftOnly`, whether or not a source
is present; `NoMftSource` is the last eligibility fact, so it names a missing source only where a source could help.
A rescan cannot recover the root while the source remains null. Usable cached
blocks still open, and a failed rescan retains an existing block. Walk
roots ignore the source. Watch start reports `NotApplicable`, carries no
failure exception, and records no watch request.

Every producer writes every eligible record. `MftScanOptions.IncludeFreed` controls freed-record
inclusion independently. Scan progress reaches the application as `IndexScanProgress`
through `FileIndexOptions.ScanProgress`. A block that fails validation is disposed
and its scan fails; a block that passes transfers to the index.

### Mixed producers and root failures

`FileIndexOptions.Producer` (`ProducerSelection`) chooses how each root is read. `Automatic`, the
default, scans the MFT through `MftSource` when the volume is eligible and otherwise walks, reporting the reason in
`RootStatus.MftUnavailable`; `MftOnly` never walks; `WalkOnly` walks the directory tree and never touches
`MftSource`. An application can open indexes over both and query them together through `FileIndexSet`:

```csharp
var roots = new RootKey[]
{
    new VolumeKey('C'),
    RootKey.FromDirectory(walkRoot)
};
```

A broker launch that the user declines or that times out is an eligibility reason at an open's cold scan
(`ElevationDeclined`, `BrokerUnavailable`), so `Automatic` walks. A failed MFT scan never falls back to a directory walk. Walk roots accept a null
`MftSource` and report `Watch.IsSupported == false`; a watch start reports `NotApplicable` for
them, and `RescanAsync` refreshes them.

A root that settles `RootState.Failed` has no block, and `RootStatus.Failure.Kind` says why:

| Kind | Meaning |
| --- | --- |
| `CacheDeclined` | `CacheMode.ExistingOnly` found no usable cached block, or one from another producer, and forbade a scan. |
| `CacheIdentityMismatch` | `CacheMode.ExistingOnly` found a block whose cache tag differs from `FileIndexOptions.CacheTag` or whose scan shape differs from the open's. |
| `InUse` | `CacheMode.ExistingOnly` found the block owned by another live `FileIndex`. |
| `CacheDirectoryUnusable` | `CacheMode.ExistingOnly` could not create or secure the cache directory; the message says why. |
| `ProducerFailed` | The selected producer ran and failed. |
| `MftUnavailable` | The MFT could not serve the root: `MftOnly` found the volume ineligible, no `MftSource` was available for a scan, or a broker launch or elevation failed during an `MftOnly` open or a rescan. `RootStatus.MftUnavailable` says why. |

`RescanAsync` clears `Failure` only after successful publication. A failed attempt can retain a `Ready` block with `ProducerFailed` or `MftUnavailable`. `CacheMode.ExistingOnly` opens still report their cache refusal before attempting production.

For implementation details, see [scan protocol](broker-lifetime.md#scan-protocol)
and [block sizing and parse threads](broker-scan-tuning.md). The open
and terminal scan-progress contracts are in [watch lifetime](watch-lifetime.md).

## 4. Start and stop a root's watch

Each lifecycle verb on `FileIndex` acts on its single root and returns one
`RootOperationResult`:

```csharp
var start = await index.StartWatchingAsync(cancellationToken);
if (start.Outcome == RootOperationOutcome.Failed)
{
    Console.Error.WriteLine(
        $"Root {start.Root} did not start: {start.Exception}");
}

var catchUp = await index.WaitForCatchUpAsync(cancellationToken);
```

Use `StopWatchingAsync(cancellationToken)` and `RescanAsync(cancellationToken)` on each `FileIndex`. See
[watch lifetime](watch-lifetime.md) for admission, start readiness, catch-up waits,
fault consumption and block replacement.

Check that `catchUp.Outcome` is `RootOperationOutcome.Succeeded` before relying on replay having reached the
journal position sampled when the watch started. Even then, a file held open by a writer can change size and
last-write time with no further journal record until close, so a watched row and a fresh scan can hold different
known values. A watched directory's `LastWriteTime` and `IsLastWriteTimeKnown` stay unchanged when a child is
created, renamed or deleted without a parent record. Take a fresh file system observation or rescan after writers
close where current metadata is required.

## 5. Handle faults and recovery

Subscribe before starting a watch:

```csharp
index.WatchChanged += change =>
{
    if (change.Fault is { } fault)
    {
        Console.Error.WriteLine(
            $"Root {fault.Root}: {fault.Kind}, {change.Watch.State}, " +
            $"automatic recovery: {fault.IsRecovering}");
    }
};
```

Use [watch lifetime](watch-lifetime.md) to interpret fault kinds and recovery state,
[session ownership](broker-lifetime.md#session-ownership) for a completed `Ended`,
and [checkpoint loss](checkpoint-loss.md) for `JournalCatchUpLostException`.

To follow state without polling, subscribe to `WatchChanged`, then seed from
`Status` through the same version check:

```csharp
var gate = new Lock();
var applied = new Dictionary<RootKey, long>();
void ApplyWatchState(RootKey root, RootWatchStatus watch)
{
    // The check and the publication share one lock, so an older event
    // delivered concurrently can never publish after a newer one.
    lock (gate)
    {
        if (applied.TryGetValue(root, out var version) && version >= watch.Version)
        {
            return;
        }

        applied[root] = watch.Version;
        Publish(root, watch.State);
    }
}
index.WatchChanged += change => ApplyWatchState(change.Root, change.Watch);
var status = index.Status;
ApplyWatchState(status.Root, status.Watch);
```

`Status` carries no fault, so handle `change.Fault` of every event outside that version check, as above.
The snapshot, version and callback-reentrancy rules are in
[watch lifetime](watch-lifetime.md). Queue lifecycle work to run after the handler returns.

## 6. Recover from a lost scan catch-up

Read the root's `RootWatchStatus.CheckpointLoss` using
[checkpoint loss](checkpoint-loss.md) and its [growth-target rules](checkpoint-loss.md#journal-growth-target).
[Lost scan catch-up](broker-scan-tuning.md#lost-scan-catch-up) describes the tuning
workflow. If the target exceeds Windows' 4 GiB limit, rescan directly without querying the live
journal settings or offering growth. For a target within the limit, the example assumes the user
has consented to growth.

```csharp
const long windowsJournalLimitBytes = 4L * 1024 * 1024 * 1024;

if (index.Status.Watch.CheckpointLoss is { } loss && loss.TryGetGrowthTarget(out var target))
{
    if (target.MaximumSize <= windowsJournalLimitBytes &&
        target.MaximumSize > index.QueryUsnJournalSettings().MaximumSize)
    {
        await session.GrowUsnJournalAsync(loss.Volume, target, cancellationToken);
    }

    var result = await index.RescanAsync(cancellationToken);
    if (result.Exception is not null)
    {
        Console.Error.WriteLine($"Rescan {result.Root}: {result.Exception}");
    }
}
```

If watching has not been requested, follow the successful rescan with
`StartWatchingAsync(cancellationToken)`.

## 7. Growing a journal

See [control requests](broker-lifetime.md#control-requests) for growth cancellation,
write completion and reply timeouts, and [sizing the block](broker-scan-tuning.md#sizing-the-block)
for the producer's internal volume query.

## Diagnostics

Configure diagnostics after the early `ElevatedEntryPoint.RunBrokerIfRequested` dispatch returns
false. Create the application-owned directory, then enable diagnostics in one call:

```csharp
Directory.CreateDirectory(appDataDirectory);
BrokerDiagnostics.Enable("client", appDataDirectory);
```

See [diagnostics configuration](broker-lifetime.md#diagnostics-configuration) for
environment opt-in, role and child-path validation, drop notices and journal self-filtering.

## Deployment checklist

- Target .NET 10 and Windows x64.
- Reference the `MFTLib` NuGet package; SDK-style consumers resolve
  `MFTLibNative.dll` through the package's runtime assets.
- Publish an executable app host and launch that `.exe`.
- Dispatch `ElevatedEntryPoint.RunBrokerIfRequested` before normal app startup.
- Create one `BrokerSession` for the consumer session and retain ownership of it.
- Create one source with `session.CreateIndexSource()` and assign that same instance to every index
  of the session. Every call returns a new source, and indexes share a volume scan only when they
  share the instance.
- Observe `Ended`, per-root start results, watch faults, and lost catch-up.
- Dispose indexes before disposing the session during application shutdown.
