# Test isolation

MFTLib.Tests runs eligible test classes in parallel by default. Its
`MSTestSettings.cs` assembly declaration uses `ExecutionScope.ClassLevel` and
`Workers = 0` (the machine's logical processor count); methods within a class
remain sequential. Classes marked `[DoNotParallelize]` run in the isolated
nonparallel set.

MSTest 4.5.1 runs the parallel set first and the `[DoNotParallelize]` set
afterwards, one test at a time, so a nonparallel class never overlaps any other
class. `TestExecutionManager.ExecuteParallelizedTestsAsync` awaits
`Task.WhenAll(tasks)` before executing the nonparallel set
([pinned source](https://github.com/microsoft/testfx/blob/v4.5.1/src/Adapter/MSTestAdapter.PlatformServices/Execution/TestExecutionManager.ParallelExecution.cs)).
That phase order is an implementation detail, so framework upgrades and
scheduling changes require the qualification below. A class that only reads
shared state (for example `PlatformBranchTests` resolving a relative path)
stays parallel because every class that writes that state is nonparallel.

A test class must carry class-level `[DoNotParallelize]` when any of its code
(including helpers, nested types and async state machines) does one of these:

- calls a process-wide seam or its `ResetToDefaults` (the native delegate seams below, and
  any other static mutable field, static property setter, `ResetToDefaults`, `Enable`,
  `OverrideJournalWindow`, or access to the `BrokerDiagnostics.Dependencies` owner in MFTLib,
  MFTLibTestExtensions, the samples or Benchmark, for example `BrokerLauncher`,
  `BrokerDiagnostics`);
- changes `Environment.CurrentDirectory`, an environment variable, `Console` output,
  error or input, `Environment.ExitCode`, an `AppContext` switch, the default thread
  culture or the thread pool size;
- uses a fixed, non-unique file, directory, pipe, mutex or port name. Use `Guid` or
  `TestVolumeSerial.GetNext()` names instead; none of the current tests need an exception.

`NativeSeamIsolationTests.NativeSeamReferences_RequireClassLevelDoNotParallelize`
enforces the first two bullets from compiled IL and fails with the class and member
named; its fixtures include non-executed violation controls and isolated or read-only
controls. The third bullet is not detectable from IL and is a review rule.

Qualify scheduling changes with three consecutive green runs using 32 ClassLevel
workers on both Windows and Linux, plus normal pull-request CI. Pass
`-- MSTest.Parallelize.Workers=32 MSTest.Parallelize.Scope=ClassLevel` to
`dotnet test`, retaining the existing platform filters, and record serial-before
and parallel-after wall clock and per-run results in the pull request. A code
change after a qualifying run invalidates it on both operating systems. Fix
missing class isolation or genuine isolation defects; never add exclusions to
hide failures. If the runs cannot stay green, revert the scheduling change
and name the failing classes in the issue. Tests that need administrator rights
(`TestCategory=RequiresAdmin`) are not part of the unelevated runs and are
qualified only by the elevated coverage job.

Tests that reference the process-wide native hooks in `MFTLibNative.Hooks`,
`FileUtilities.Hooks` or `Kernel32.Hooks`, including calls to their `ResetToDefaults`,
must carry class-level `[DoNotParallelize]`, cleanup resets, and one explicit
control-code dispatcher when a scenario needs multiple `DeviceIoControl` operations. Keep cleanup
resets, but do not rely on them for isolation from concurrently running test classes. The same rule
applies to any static method or property accessor of `NativeTestHooks` (the native failure-injection and observation
hooks), whose calls mutate process-global native state. The guard checks compiled
IL references, including nested generated methods and local test helpers. Run it
on Windows as well as Linux: the Linux build leaves out the real WMI tests and its
run filters out `UsnJournalSyntheticTests`. For stress validation, use 32 ClassLevel
MSTest workers with the existing Linux platform exclusions in `scripts/coverage-linux.sh`;
do not add new exclusions to hide seam races.

The shared `MFTLibNative.Hooks` object owns ABI-query, controlled parse (buffered and streaming), inline-content read and result-free substitutions. `FileUtilities.Hooks` owns ordinary and watch-volume handle substitution. `Kernel32.Hooks` owns CreateFile, OpenFileById, last-access marker, DeviceIoControl, GetDiskSpaceInformation and volume-serial read substitution. These are process-global even though the delegates are instance fields. Tests accessing the objects or their members require class-level DoNotParallelize and restore defaults only after their operations have stopped. `NativeSeamIsolationTests` recognizes the hooks-object types and their access fields, including calls through generated methods and test helpers. Higher-level broker and local-producer tests inject IVolumeAccess instead.

The retained native substitutions remain for targeted low-level testing:
- `MFTLibNative.Hooks._getMftNativeAbiVersion`: ABI-mismatch handling in `MftResultTests.Batches.cs` and `MftDumpInputFaultTests.cs`.
- `MFTLibNative.Hooks._parseMftRecordsWithProgress`: callback exceptions, NaN progress samples, and synchronous delivery in `MftVolumeTests` and `MftProgressParseFixture`.
- `MFTLibNative.Hooks._freeMftResult`: freeing deliberately constructed malformed ABI buffers in `MftResultTests` and `MockVolumeTests`.
- `FileUtilities.Hooks._getVolumeHandle` and `_getWatchVolumeHandle`: fixture-file scans and cancellable idle-pipe tests using owned handles without privileged live volumes.
- `Kernel32.Hooks._createFile`, `_deviceIoControl`, and `_getDiskSpaceInformation`: volume-open flags and error paths in `MockVolumeTests`, plus synthetic geometry, disk-space and grow buffer injection.
- `Kernel32.Hooks._openFileById`, `_markLastAccessUnchanged` and `_createFile`: refused plain opens, marked opens and markers in `PreserveLastAccessTests`; by id the plain handle opened first is kept when the marker is refused, and by path the plain open follows.
- `Kernel32.Hooks._openFileById`: each Win32 error of a refused open by id, and the exception type it becomes, in `FileEntryOpenExceptionTests`.
- `Kernel32.Hooks._createFile`, `_openFileById` and `_readVolumeSerialByHandle`: opened reference handles counted, failed, raced and declared dead in `VolumeReferenceTests`.

`Persistent` and `ExistingOnly` opens (null `FileIndexOptions.CacheMode` is `Persistent` for non-dump sources)
require an explicit nonblank `FileIndexOptions.CacheDirectory` and a non-null `FileIndexOptions.Root`.
Missing configuration throws `ArgumentException`
before creating a directory. Tests supply temporary directories they own. `Disabled` opens
require no cache path and ignore supplied paths without resolving or creating
them. A dump source supplies its own volume: validation runs first and requires
null `Root`, `CacheMode` and `CacheDirectory`, and
default `CacheTag`. Every non-null cache mode, including `Disabled`, is rejected.

MFTLib.Tests activates journal isolation from a module initializer, through
`MFTLibTestExtensions.JournalIsolation.ForbidLiveJournalReads()`. Consumer test
assemblies must call it from their own `[ModuleInitializer]`; referencing the
assembly alone does not activate it. Activation is one-way and idempotent, has
no reset and is not inherited by child processes.
Opening a volume reads the live USN journal to decide
whether a cached block's checkpoint is still resumable, and a faulting watch
reads it again to decide whether that volume's position is still in the journal,
so a test that warm-starts or watches a synthetic MFT-kind block over a volume
letter that happens to name a real NTFS volume would have that block rejected as
`JournalRecreated`: a synthetic journal identifier never matches a real one. The same
test would cold-scan on one machine and warm-start on another.

Journal isolation does **not** throw. Warm-starting is a
legitimate thing for a test to do and most such tests have no interest in the
journal, so the guard returns "cannot say", which is exactly what a volume with
no readable journal already answers; the outcome becomes deterministic instead
of becoming an error. Without a synthetic override, a new index opened under the guard reports no
CheckpointLoss from journal observations. Consumer tests can call
MFTLibTestExtensions.JournalIsolation.OverrideJournalWindow with a
Func<VolumeKey, SyntheticJournalWindow?> to supply real open-time and watch-fault
checks. SyntheticJournalWindow carries JournalIdentifier, FirstUsn, NextUsn,
AllocationDelta, and MaximumSize; null means "cannot say" and never falls back
to a live read. The callback is evaluated for each query and may run on any
root's pump thread, concurrently for different roots, so mutable per-root
observations need synchronization.

The data owner is `JournalCheckpointCheck.Hooks` (`JournalHooks`), and the exclusive scope owner is `ProcessGlobalScope` through public `JournalIsolation.OverrideJournalWindow`. Nested and overlapping scopes throw InvalidOperationException. Callback publication is volatile, and mutable callback captures must be independently synchronized. Disposal does not drain callbacks already in flight, and restores the guard-controlled observation behavior exactly once, including when a using block exits through an exception; it does not clear reports already recorded on an index. The one-way live-read guard stays enabled after scope exit and is not inherited by children. Mark the entire consumer fixture nonparallel (class-level [DoNotParallelize] in MSTest), keep the scope alive through all awaited work, and stop/dispose indexes and watches before disposing it.

MFTLib.Tests calls `JournalIsolation.OverrideJournalWindow` directly for every journal override, sharing the public scope's single-active ownership. Explicit live-reader cases in `UsnJournalVolumeInteropTests` use a private `ReadLive`, which converts `JournalCheckpointCheck.ReadLiveJournal` observations into `SyntheticJournalWindow` values. The guarded-versus-explicit-read test supplies a fake volume handle and journal bytes through the native hooks; the real-volume test exercises the unelevated handle against the host journal. The unisolated-read test passes a fresh `JournalHooks` to `JournalCheckpointCheck.ReadJournal` over the same fakes, which takes the live read while the process-wide guard stays active. A null observation remains unknown. The one-way guard is never reset.

`RootResolution.Hooks.VolumeFactsOverride` is the process-global volume-facts seam, owned exclusively through public `SyntheticVolumeFacts.Override` and `ProcessGlobalScope`. Per-options facts from `SyntheticVolumeFacts.Apply` win without invoking the global reader. A null result and a disposed scope read the platform. Activation is `SyntheticVolumeFacts.AllowOverrides()`, called from the test assembly's module initializer (MFTLib.Tests does so beside `ForbidLiveJournalReads`); it sets `RootResolution.Hooks.VolumeFactsOverridesAllowed` one way and idempotently, is not inherited by child processes, and `Override` throws `InvalidOperationException` before it. Tests prove the unactivated path through the internal `SyntheticVolumeFacts.RequireActivation` on a fresh `RootResolutionHooks`. Callback publication is volatile, callbacks for different opens may overlap, and disposal does not drain active callbacks. Consumer fixtures are class-level nonparallel, hold the scope through all index work, and dispose indexes before the scope. MFTLib.Tests also clears the hook in cleanup after disposing the scope.

## Shared scenario fixtures

`VolumeScanRegistry.Process` is process-global state. A test class referencing that getter carries
`[DoNotParallelize]`; cleanup checks that its own keys are no longer live, never resetting live scans.
`NativeSeamIsolationTests` checks the compiled member reference with an unexecuted violation control.
Sharing tests normally inject a private `FileIndexOptions.ScanRegistry`, unique serials, a source instance and
owned cache directories. `SharedScanFixture` supplies that isolation and deterministic production gates, so those
classes remain parallel. `IndexPublication` observes a real publication leaving its write gate instead of assuming
a rescan performs synchronous work before returning its task.

TestSupport owns temporary resources. `TempDirectory` gives each owned root a GUID
and supports a deferred path for missing-directory scenarios. On disposal, it attempts
one recursive delete. An absent directory is a no-op. Other `IOException`s are tolerated
only on Windows, where a still-locked file can leave the directory behind. All other
deletion failures propagate. `TempFile` composes `TempDirectory` and owns one
file inside it, so anything a test creates beside it lives under the same
disposable directory owner. Dispose indexes, watches,
enumerators, writers, handles and mapped blocks before disposing their directory
or file owners.

Helper methods that allocate a mapped block or temporary directory return a
composite disposable or accept a caller-owned `TempDirectory`; they never discard
the owner path after opening a mapping. Raw `Path.GetTempPath()` in `MFTLib.Tests`
is limited to `TempDirectory`, `TestBlocks.Options` (a unique delete-on-close block file),
and temp-path assertions/inputs (`ElevatedEntryPointTests`, `BrokerDiagnosticsTests`,
`SyntheticVolumeFactsTests`, `WindowsFileByIdTests`, `WatchArgumentsTests`, and
`DefenderExclusionSequenceTests.AssertNoScriptFile`). Non-existent path literals
that never touch disk use `AppContext.BaseDirectory`, `TestRootDirectory.For(...)`, or
a `TempDirectory(..., create: false)` owner.

`TempFile` owns one uniquely created temporary file; dispose its streams before
disposing the owner. `NativeTestHooks.ParseImage(byte[] image, uint bufferSizeRecords = 256)`
opens a null-device handle via `OpenMemoryVolume`, pins the image so native volume reads
are served from memory, parses it, and disarms the memory source, unpins the image, and
releases its handle and native result before returning a marshalled `MftParseResult`
metadata snapshot. For scenarios whose subject is real file I/O (such as EOF, short reads,
or aligned file reads), use `NativeTestHooks.ParseImageFile(byte[] image, uint bufferSizeRecords = 256)`,
which writes the image to a `TempFile`, parses its read stream, and releases the stream,
native result, and file. `ParseHandle(IntPtr volumeHandle, uint bufferSizeRecords = 256)`
borrows a caller-owned handle and returns a nullable metadata snapshot, preserving native
result-allocation failure as null.
Copied error strings and scalar fields survive release; `Entries` and `EntryStrings`
are freed pointer values that may be checked for nullness but never dereferenced.
Scenarios own geometry overrides, failure injection and cleanup resets, and their
test classes require `[DoNotParallelize]`.

`IndexTreeFixture` owns a tree and a cache directory. Its default tree contains
`Documents/readme.md` with `hello`; custom-tree scenarios opt out of that seed and
write their own data. Its `Options` method retains explicit producer,
serial and cache-mode choices, and `TreeRoot` and `CacheDirectory` expose the owned paths. `CheckpointLossFixture` adds MFT cache seeding and
named roots; scenario code still owns watch and fault choreography.

The cache is a `MemoryCacheDirectory` unless the fixture is built with `diskCache`:
`Options` and `WithCache` apply it, and `CacheStore` is the store test code reads and seeds
through (`TestBlocks`, `SeededBlocks` and `WatchGrowthFixture` take it, and test producers pass
the request's `Store`). A memory cache's name
must never reach the disk: `MemoryCacheGuard` deletes a directory created under it at disposal
and throws, so a test that bypasses the store fails instead of leaving residue. A class whose
point is the real file (byte rewrites, held handles, deleting a file to prove a mapping was
released, crash residue, flush counts) overrides `IndexTreeTestBase.UsesDiskCache` with a
comment saying why; a single such test builds its own disk fixture
(`CheckpointLossFixture.OnDisk`, `SharedScanFixture(diskCache: true)`). `WatchHarness` and
`CrossRootScenario` always use a memory cache.

Blocks a test builds outside a fixture follow the same rule: a class whose subject is not the file store keeps them in
memory. `SyntheticBlockBuilder` holds its block in a memory store unless built with `onDisk: true` (the byte-level
`BlockFile` tests, flush races and scheduled deletes pass it), and `Apply` points a production open at that store.
`MemoryBlockDirectory` (or `MemoryBlockDirectoryTestBase`) replaces a `TempDirectory` in a class that builds blocks with
`TestBlocks`: `TestBlocks.Create` and `Options` find the store from the path's directory, a block with no path goes to
the shared `MemoryBlockDirectory.Anonymous` store, and a reopen passes the directory's `Store` to `BlockFile.Open`. Tests
over a dump or synthetic MFT source set `BlockStore = MemoryBlockDirectory.Anonymous` on their options so the private and
`CacheMode.Disabled` scratch blocks stay in memory; producers build into `request.Store`. Disposal fails a test that
created a memory directory's name on the real disk. Block files left on disk are either the subject of the class (the
file store contract, owner locks, rename and replacement, delete-on-close, flush, raw byte rewrites, file errors, crash
residue, and the broker and sample-host paths that open their own indexes) or suites explicitly deferred to later
rollout work (such as `FileIndexConcurrentRescanTests` and `MftDumpBlockProducerTests`).

The tree is real unless a class overrides `IndexTreeTestBase.UsesMemoryTree`: the fixture then builds a
`MemoryDirectoryTree` (seeded with `Documents/readme.md` unless `SeedDocuments` is false), points
`Options` and `WithTree` at it as the options' internal directory source, and `TreeRoot` names a directory that is
never created. The test edits the tree through `MemoryTree` (`AddFile`, `AddDirectory`, `Remove`, `FailRead`) instead of
`File` and `Directory`, and the next scan or rescan reads the edit. The source is instance-scoped, carried on the
options, so such classes stay parallel and need no resets. Disposal fails a test that created the memory tree's
name on the real disk, as `MemoryCacheGuard` does for the cache. Options a test builds itself (rather than through
`Fixture.Options`) wrap them in `Fixture.WithTree`. Classes whose subject is the real file system keep real trees:
pruning by real attributes and reparse points, long and non-ASCII names, junction resolution, and any case that opens
a file behind an entry. `MemoryDirectoryTreeTests` pins that the memory source and the file system serve the same
entries for one tree. A read of a path outside the tree finds no directory, as on a file system.
A second root beside the first takes its own tree from `AddMemoryTree` and `DirectorySource` on that root's options.
The shared fixtures (`CheckpointLossFixture`, `SharedScanFixture`, `OpenScenario`, `TwoRootQueryFixture`) and every
class that builds an `IndexTreeFixture` for a walk or an MFT source use memory trees. The real trees left are
`FileEntryOpenTests` (the file behind an entry) and `WalkProducerRealFileSystemTests`, which turns
`UsesMemoryTree` off on `WalkProducerTestBase`.

MSTest classes sharing an index tree inherit `IndexTreeTestBase`. Its inherited
`InitializeIndexTree` creates the fixture and a unique serial before derived
`TestInitialize` methods run. `TreeRoot` and `CacheDirectoryPath` expose the owned
paths; `SeedDocuments` defaults to true and empty-tree scenarios override it to
false. Scenarios needing a unique volume identity pass `UniqueVolumeSerial`
explicitly to the fixture's options. Derived setup owns only scenario data.
Derived disposal preserves hook resets and releases indexes and additional
resources before calling `base.Dispose()` in a finally block. Async owners await
index disposal before base cleanup; repeated directory disposal is safe. Helpers
constructed inside tests keep explicit `IndexTreeFixture` composition and their
own disposal scopes. Isolation attributes remain on the concrete test classes.

`BrokerHostFactory` constructs scripted hosts, `ScriptedJournalStreams` owns the
cancellable one-batch stream, and `JournalWindows` owns internal journal windows
and overrides. Journal overrides still require class-level isolation and the
scope/lifetime rules above. Consumer-facing journal isolation tests exercise the
public scopes directly.

The test host owns the real-time bound on every test.
`MFTLib.Tests/MFTLib.Tests.runsettings`, named by the test project's
`RunSettingsFilePath`, sets MSTest's `TestTimeout` to 600000 ms (10 minutes) with
`CooperativeCancellationTimeout`: at the limit MSTest cancels
`TestContext.CancellationToken`, so a wait given that token (asynchronous, or a
blocking `Task.Wait(token)`) fails its test by name and the run continues; hand a
test's waits that token. Native coverage passes `native-coverage.runsettings`
to `dotnet-coverage collect`, which reads it as coverage configuration only, so
the `dotnet test` it launches still applies the project file. A wait that never
observes the token (a plain `await`, a blocking wait without it) is not ended by
the cooperative timeout. The project runsettings also enables the 15-minute
Blame hang collector on ordinary CLI and IDE runs. It writes a test-host dump,
names the running test and ends the run unless an outer job guard ends it first.
The default (non-cooperative) mode was measured to starve broker tests under
load, so it is not used.

No test carries its own real-time bound: there is no per-wait guard constant, and
the banned timed waits, including `WaitHandle.WaitOne(int)`, are build errors.
Read a signalled state without waiting (`CancellationToken.IsCancellationRequested`,
`ManualResetEventSlim.IsSet`) or await the signal; a native-signalled event is awaited
with `IdleUsnPipe.AwaitSignalAsync`. Protocol timeout assertions and fake-clock inputs
remain independent scenario data.

## Temporary entries

A test removes what it creates under the temp folder, on every exit path: take
files and folders from `TempDirectory` or `TempFile` with `using`, or from a
field the class disposes. A fake producer builds its block from the request, so
a delete-on-close request stays delete-on-close.

`RunTemporaryRoot` enforces this in MFTLib.Tests. At assembly initialize it
points `TEMP`, `TMP` and `TMPDIR` at a private `mft-run-<8 hex>` folder, so
`Path.GetTempPath()` (and every child process) stays inside it and concurrent
runs do not see each other. At assembly cleanup it retries the folders that
were still locked when disposed, fails the run naming every `mftlib-` or
`broker-process-block-` entry left in the root, and deletes the root. A killed
test host runs no cleanup and leaves that one root behind.

## Wall-clock ban

New tests must not introduce real time; existing uses are being retired in
stages. A real-time wait or measurement fails a correct run on a slow runner
and lets a broken run pass on a fast one. MFTLib.Tests and
MFTLibTestExtensions reference `Microsoft.CodeAnalysis.BannedApiAnalyzers`, and
`MFTLib.Tests/BannedSymbols.txt` lists the banned symbols as documentation
comment IDs. Each project raises RS0030 to an error through
`WarningsAsErrors`, so a banned call fails the build. The ban has no
suppressions, no `#pragma` exemptions and no baseline of grandfathered sites.
A symbol joins the list once its last test use is converted.

The sanctioned replacement depends on what the test needs time for:

| Purpose | Replacement |
| --- | --- |
| Reading the clock or measuring elapsed time (`Stopwatch` and `TimeProvider.System` are banned too) | The production class takes a `TimeProvider`; the test passes a `FakeTimeProvider` (`Microsoft.Extensions.TimeProvider.Testing`) and reads it. |
| Timers, heartbeats, intervals, throttles | The test advances the `FakeTimeProvider` with `Advance`. |
| Sleeping until something happens, or polling a condition | Await the event itself, or a `TaskCompletionSource` that the code under test or a test double completes. A double that parks until its operation is cancelled awaits `CancellationWaits.UntilCancelledAsync(token)`. |
| A timestamp the code under test only records | A fixed `DateTime` value. |
| Asserting that something has not happened yet | Order the check against a gate the test controls; never against a delay. |
| Bounding a wait so a broken test cannot hang | Add no bound: the test host's per-test timeout above is the bound. Await the signal, passing `TestContext.CancellationToken` where the API takes a token (`await signal.WaitAsync(token)`, `task.Wait(token)`, `gate.WaitForRelease(token)`), so the cooperative timeout fails that test by name. A blocking double without a token parks on `token.WaitHandle.WaitOne()` or `WaitHandle.WaitAny` over its signal and the token's handle. |

Production code takes its clock through internal constructors or options
(`TimeProvider` parameters on the broker, block writer and index classes), so
converting a test changes no public member.

`TestBlocks` centralizes production-backed block setup in the test assembly.
`Create` returns an incomplete, unseeded block owned by the caller; `Options`
supplies the same defaults to named-section and low-level construction tests.
An omitted path uses the shared `MemoryBlockDirectory.Anonymous` store with
delete-on-close; a supplied path uses the `MemoryBlockDirectory` registered for
its directory (or remains caller-owned and persistent on disk when outside a
memory block directory) unless explicitly overridden.
Capacities are exact (the name pool is measured in bytes), and root row zero
is the default for every producer. `WriteCache` completes and closes an
inspection seed after any requested post-completion mutation;
`WriteInvalidCache` writes deliberately invalid content for deletion tests.
Neither seed creates an owner lock. `SyntheticBlockBuilder` writes mapped
rows independently of the production writer and remains the fixture for
tests requiring that independence. Dispose mapped blocks before their
temporary-directory owners.

## Broker client and launch dependencies

Each BrokerProcess owns one internal ProcessHooks object through Hooks.
Hooks.PendingRequestCount reads the reservation table under the process state lock.
Hooks.AfterControlWriteLockAcquired runs with the control write semaphore held,
outside the process state lock, immediately before caller cancellation is checked.
It must not throw or wait for another control writer.
Hooks.InlineContentRequestsPerChunk is the inline content chunk limit:
BrokerProtocol.MaximumInlineContentRequestsPerFrame unless a test lowers it to cross
a chunk boundary with a few requests. Configure callbacks and the limit before
starting the operation and keep captured state alive until its work has drained.
These hooks are instance-local and do not themselves require DoNotParallelize.

FileIndexBrokerInlineContentTests lower the limit to three requests on every non-bulk
broker fixture. One test, marked for Windows Release only, moves a real full chunk end
to end at the default limit: Debug builds (including Linux coverage and Windows
native-coverage) never execute it, and the test host's per-test timeout is its only bound
(issue 1186).

The channel-open disposal test uses ScriptedBroker's pipe-factory wrapper and
TestGate to hold delivery of an already-connected stream. It routes ChannelOpened
before disposing the process, then releases the connection result and verifies
that tracking rejects the volume and disposes its pipe before writing a request.
Release gates in finally blocks and observe the pending open before fixture cleanup.

BrokerLauncher.Dependencies is the process-global LaunchDependencies owner of
_elevationProvider, _getProcessPath and _startProcess. Its defaults are
ElevationUtilities.DefaultProvider, Environment.ProcessPath and Process.Start.
Tests accessing that owner or its members require class-level
DoNotParallelize and call Dependencies.ResetToDefaults only after their launches
and sessions have stopped. NativeSeamIsolationTests recognizes the owner type
and its access field, including access through helpers and generated methods.

DefaultElevatedEntryRunner captures TimeProvider, Action<int> and the connect timeout at construction.
Its production constructor uses TimeProvider.System, Environment.Exit and BrokerLiveness.ElevatedConnectTimeout.
Internal entry dispatch also receives an explicit exit action for rejected
diagnostics arguments. Tests supply recording actions to both routes; runner
cleanup cannot change an existing runner's captured exit action. Fixtures that
also replace native or diagnostic state remain nonparallel and drain that work
before restoring its defaults.

## Broker diagnostics dependencies

`BrokerDiagnostics.Dependencies` is the process-global `DiagnosticsDependencies`
owner. It holds the diagnostics state itself: the forced opt-in, destination (role and
log path, replaced as one value), client log path, include-self flag, the lazy writer's
file append and current writer; the `BrokerDiagnostics` static
API reads and writes them through it. `InstallWriter` installs a sink-injected writer
and completes its predecessor under the same writer lock used for writer creation and
queue admission. Append
I/O happens on each writer's drain outside that lock. `ResetToDefaults` completes
and detaches the current writer and restores process diagnostics configuration.
The existing isolation detector recognizes both the owner field and its members.

Fixtures using the owner or changing diagnostics configuration require class-level
`DoNotParallelize`. Stop brokers and logging tasks, release sink gates, complete each owned writer, and await its `Completion` before resetting configuration or deleting its files. Await retired writers through their retained instances: process-level operations observe only the current writer. `FlushAsync` remains an accepted-record snapshot and does not close the sink. Reset is synchronous and is not a drain wait. The public `BrokerDiagnosticsIsolation` facade retains its client-log flush/reset contract; elevated sink ownership is internal.

`BrokerDiagnosticsWriter` captures its append sink and role provider. The lazily created
writer instead appends each line to the file of the destination it was queued with, so
`Enable` never redirects a queued line. Flush
snapshots accepted records under the queue-admission lock and completes when
those records have been processed, including failed append attempts. Refused
enqueues are counted as drops but do not increase the flush target. Gated sinks
test saturation, pending flushes and recovery without callbacks inside accounting.

Each `BrokerDiagnosticsLogFilter` captures its own file-reference resolver. The
default is the real resolver. A host captures a filter factory and creates a
fresh filter for every watch; tests pass resolver-owning factories through the
internal constructor. Resolver-only instances need no global reset. Fixtures
that also enable diagnostics or change environment variables remain nonparallel.

Replacement routing is tested before and after installation with blocked sink
I/O and one or two replacements, asserting exactly one delivery per accepted
line and refusal by retired writers. Acquisition and admission are one critical
section, so a replacement cannot occur between them. Full-queue flush tests hold
the first and final accepted appends, refuse another enqueue, and verify one
drop notice and completion only after the accepted lines drain.

## FileIndex component injection

Each FileIndex owns one internal Hooks object of type FileIndex.IndexHooks.
Public OpenAsync creates a fresh default object. Tests that replace cache listing
use OpenWithHooksAsync(options, hooks, cancellationToken), which supplies that
object to construction before any root settles. A hooks object belongs to one
index and is instance-local, so it needs no DoNotParallelize. FileIndex.Hooks.cs
documents each member's lock context and waiting restriction. Release test gates
in finally blocks, and dispose the index before discarding callback state.

| Member | Purpose | Test owner |
| --- | --- | --- |
| `EnumerateCacheFiles` | stale-sibling sweep listing, when the scan takes the owner lock at open or on a rescan | `FileIndexResilienceTests.RetiredSiblings.cs:OpenAsync_CacheMode_RetiredSiblingListingFails_OpensAndLeavesTheSibling` |
| `RootsReadBeforeLock` | Roots read before the state lock | `FileIndexRootStatusTests.cs`; `FileIndexQueryTests.cs:RootAcrossDisposalAsync` |
| `ReaderAdmitted` | query admitted, before first row | `FileIndexDisposeCancelsQueryTests.cs:ReadAcrossDisposalAsync`; `SubtreeAnchorTests.cs` |
| `LifecycleGatesTakenForDisposal` | disposal holds lifecycle gates | `FileIndexDisposalOrderTests.cs` |
| `DisposedFlagSet` | disposed flag set, before cancel | `FileIndexAdmittedOperationDisposalTests.cs`; `FileIndexDisposalRaceTests.cs`; `FileIndexPublicationTests.cs:Open_LastViewDetachingInTheCommitWindow_DoesNotPublish` |
| `PublishInsideWriteGate` | every publish attempt of the creator's scan (warm adoption, each cold-open attempt, rescan, recovery), inside the write gate | `FileIndexPublicationTests.cs:PublishHook_InstalledByTheCreator_CountsEveryPublishAttemptOfItsScan`; `FileIndexConcurrentRescanTests.cs:BatchOnT_DoesNotWaitForUCommit`; `FileIndexWatchRescanHandoffTests.cs` |
| `RecoveryBeforeLifecycleGate` | recovery before its lifecycle gate | `FileIndexWatchRecoveryTests.cs:HoldRecoveryBeforeItsGate`; `RecoveryHolds.cs` |
| `RecoveryCompletionWrapper` | wraps recovery ticket completion | `FileIndexWatchRecoveryTests.cs:RecoveryTicketCompletion_ContinuationNotInline` |
| `BeforeRestartDecision` | before the restart decision | `FileIndexWatchRecoveryTests.RestartDecision.cs`; `FileIndexAdmittedOperationDisposalTests.cs` |
| `RestartRequested` | restart requested, before revalidation | `FileIndexWatchRecoveryTests.RestartDecision.cs` |
| `RestartBeforeRegistration` | restart before registration | `FileIndexWatchRecoveryTests.StopWindow.cs`; `FileIndexAdmittedOperationDisposalTests.cs` |
| `ApplyJournalEntriesEntered` | pump enters apply | `WatchHarness.cs:HoldFirstApply`; `FileIndexWatchRescanHandoffTests.cs` |
| `ApplyJournalEntriesInsideWriteGate` | apply inside the write gate | `FileIndexConcurrentRescanTests.cs` |
| `PumpFaultSettlementWrapper` | wraps pump fault settlement | `FileIndexBatchedOperationTests.cs`; `FileIndexWatchRecoveryTests.WaitConsistency.cs` |
| `BeforeWatchChanged` | before the Changed event | `FileIndexWatchRescanHandoffTests.cs`; fault-handoff tests |

`RecoveryCompletionWrapper` is retained for `FileIndexWatchRecoveryTests.RecoveryTicketCompletion_ContinuationNotInline`. Its callback brackets the actual `RecoveryTicket.Complete` call with a thread-static marker while a continuation requests `ExecuteSynchronously`. `TryGetRecoveryCompletionForTest` identifies the task but does not identify its completing stack. `RecoveryBeforeLifecycleGate`, producer gates and state/fault events all precede completion and cannot bracket it. Retain the wrapper so the test detects inline continuation execution rather than inferring it from timing. The wrapper runs after lifecycle release and outside the state lock; it must invoke completion exactly once, must not throw, and must not wait for disposal, which drains the ticket.

`EnumerateCacheFiles` defaults to null, which lists the index's block store. It is retained for `FileIndexResilienceTests.RetiredSiblings.cs:OpenAsync_CacheMode_RetiredSiblingListingFails_OpensAndLeavesTheSibling`. It injects `IOException` and `UnauthorizedAccessException` only at stale-sibling listing, after owner-lock acquisition, while leaving preparation and block production usable. Locked or read-only sibling files exercise deletion failures instead. Directory-wide permission changes also affect cache preparation, ownership and production, and preparation reapplies directory protection. Those filesystem scenarios do not isolate the listing-failure contract on both platforms. Supply this per-index delegate before opening, retain its state through disposal, and do not wait for an operation requiring the held owner/lifecycle gate.

### Retained observations and controls

Single access paths remain for non-substitutable test observation and gate control:
- `Task FileIndex.WaitForRootWriteGateForTest(CancellationToken)` and `void FileIndex.ReleaseRootWriteGateForTest()` in `MFTLib/Index/FileIndex.TestSeams.cs`: Tests own a real gate acquisition and release it in `finally`. Used by `FileIndexRescanCleanupTests.cs:RescanAsync_CancelledAtTheWriteGate_RestoresTheRenamedAsideCacheFile` and `FileIndexWatchFailedRescanTests.cs:CancelledPublication_PreservesFaultAndDisposesUnpublishedBlock` to test cancellation while queued at the write gate, and by handoff tests to observe publication leaving its write gate.
- `bool FileIndex.AreRootGatesFreeForTest()` in `MFTLib/Index/FileIndex.TestSeams.cs`: Nonblocking acquire/release of lifecycle and write gates under a test-controlled ordering. Owned by `FileIndexConcurrentRescanTests.cs:ApplyJournalEntries_TakesOnlyItsRootsWriteGate`, `FileIndexCatchUpLossTests.Operations.cs:CatchUpLost_HandlerRunsWithLifecycleGateHeld`, and `FileIndexDisposalOrderTests.cs:Dispose_DuringGatedRescans_CancelsThemAwaitsPumpsReleasesGates`.
- `bool FileIndex.TryGetRecoveryCompletionForTest([NotNullWhen(true)] out Task?)` in `MFTLib/Index/FileIndex.TestSeams.cs`: Exposes exact recovery ticket completion identity under the state lock. Owned by `FileIndexWatchRecoveryTests.cs:RecoveryTicketCompletion_ContinuationNotInline`, `QueuedRecovery_SupersededByConsumerStart_DoesNotScan`, and harness recovery waits.
- `IndexHooks.WatchChangeDeliveryContended` in `MFTLib/Index/FileIndex.Hooks.cs` fires after a failed `DeliveryLock.TryEnter` in `FileIndex.IndexView.Delivery.cs`, before the blocking acquire. `FileIndexWatchChangedTests.Paths.cs:FaultEventTakenByAConcurrentStop_IsDeliveredOnceInOrder` holds the subscriber the stop is delivering the fault event to until the pump has actually contended for delivery, awaiting the hook instead of polling. `BeforeWatchChanged` belongs to file-change delivery after journal application and is absent from this fault path. A signal before the lock attempt, or the final event history alone, cannot establish that the pump attempted delivery while the subscriber was held; the hook fires only after the failed attempt, so it is the deterministic race witness.

Lifecycle races are tested behaviorally without one-use test seams:
- Freedom from `_stateLock` during `WatchChanged` delivery is tested positively in `FileIndexWatchChangedTests.Delivery.cs:Handler_RunsWithoutTheStateLock_SeesItsChange_AndCannotCallLifecycleMethods`: a held subscriber permits a concurrent second thread to read `Drives` while asserting that the subscriber has not yet exited.
- Callback reentrancy rejection during disposal is tested positively in `FileIndexCallbackReentrancyTests.cs:ChangedHandler_CallsWaitWhileDisposalBegins_GetsTheGuardException`: a caller-owned deferred `Drives` read throws `ObjectDisposedException` during `ValidateBatch` materialization, which `WaitForCatchUpAsync` translates to the reentrancy guard exception.

## Broker host component hooks

Each `JournalBrokerHost` owns one internal `HostHooks` object through `Hooks`.
Configure it before serving and retain observation state until the session has
stopped. These controls are instance-local; they need no process-wide reset.
Test classes using journal overrides or diagnostics still require their existing
class-level isolation.

| Member | Purpose and execution context | Test owner |
| --- | --- | --- |
| `ScanStarting` | Records an admitted scan before its cursor query, including attempts that subsequently fail. Runs on the scan worker without pipe locks and with its parse registration held; callbacks must be thread-safe, nonblocking and nonthrowing. | `BrokerTestHarness` connects `ScriptedBrokerResources.RecordScan`; `BrokerProcessTests.TestExtensions.cs` verifies public scan-log ordering, volumes and failed attempts. |
| `HeartbeatVisited` | Signals completion of a sender pass on the dedicated background thread, outside pipe and sender-list locks. Started writes may still be in flight. Callbacks must not block, throw or wait for session disposal. | `JournalBrokerHostLivenessTests` paces fake-clock ticks and proves thread identity; `ScriptedWatchBrokerHarness` supplies `CrossRootScenario` synchronization. |
| `ParseThreads.Changed` (on `ParseThreadAllocator`) | Invoked after every admission, queued arrival, queue departure and release, outside the allocator lock, on the thread that made the change. Callbacks must not throw or block. | `JournalBrokerHostChannelTests.Allocation.cs` awaits a queue length, a share or a cancelled scan instead of polling. |

Scan progress uses a fixed 250 ms minimum interval between intermediate reports. `JournalBrokerHostTests.Progress.cs` supplies per-host `FakeTimeProvider` instances: frozen clocks exercise throttling and completion flushing, and advancing one host by 250 ms exercises emission independently of another host. Source gates and consumed pipe frames order reports against clock advancement. A source iterator can pause after a yielded batch because the real block writer reports its byte progress before requesting the next batch. Tests release all gates in `finally` before host disposal.

Liveness tests establish readiness through test-owned source gates and allocator
observations, then assert emitted frames and cancellation. Catch-up reads and
real block-flush reports are held at existing collaborator seams while fake time
advances. A completed heartbeat visit is not proof of write completion: tests
also consume the expected frames. Gates are released in local finally blocks
before disposing the host harness.

## Index-support seam ownership

`WalkLimit` holds a fixed capacity of `Environment.ProcessorCount`; tests that need contention reserve real leases with `EnterAsync` and release them in `finally`, never resize the semaphore. A test class touching a process-global owner below carries class-level `[DoNotParallelize]` and resets it in cleanup.

| Component owner/members | Lifetime | Tests |
| --- | --- | --- |
| `WalkLimit.Hooks` (`_walkQueued`, `_directoryEntered`, `_directoryExited`) | Process-global; reset after opens drain. | `FileIndexConcurrentOpenTests.Open_Walks_NeverExceedTheWalkLimit` |
| `CacheDirectory.Hooks._beforeDelete` | Process-global; runs under the owner lock, reset after deletion drains. | `CacheDirectoryDeletionLiveOwnerTests`; `CacheDirectoryDeletionTests` |
| `FileEntry.Dependencies._openById` | Process-global; defaults to `DefaultOpenById`. | `FileEntryOpenTests`; `FileEntryIncarnationTests`; `MftDumpPathTests`; `DirectHostTests` |
| `UsnJournalSettingsQuery.Dependencies._queryOverride` | Process-global; null selects the platform query. | `FileIndexJournalSettingsTests`; `MftDumpApplicabilityTests`; `UsnJournalSettingsQueryLiveTests` |
| `JournalCheckpointCheck.Hooks.ObservationOverride` and one-way guard | Process-global; exclusive scope only through public `JournalIsolation`, the guard never resets. | `JournalWindowOverrideTests`; `ConsumerJournalIsolationTests`; `UsnJournalVolumeInteropTests` |
| `RootResolution.Hooks.VolumeFactsOverride` and one-way activation | Process-global; exclusive scope through public `SyntheticVolumeFacts.Override` after `AllowOverrides`, null restores the platform read, the activation never resets. | `SyntheticVolumeFactsOverrideTests` |
| `FileSystemDirectorySource.Hooks._beforeEntryRead` | Process-global; null by default. Inside the per-entry metadata read's `try`, before reading metadata; reset after the walk drains. | `WalkProducerRealFileSystemTests` |
| `PlatformVolumeFacts.Hooks` (`_readVolumePath`, `_openDrive`) | Process-global on Windows; substitutes volume-path lookup and lazy drive probes once per root open. | `PlatformVolumeSerialTests` |
| `VolumeArrivalRegistration.Hooks._registerNotification`, `_unregisterNotification` | Process-global on Windows; substitute the configuration manager's register and unregister calls. Hold the hooks through subscription disposal so the callback context is freed. | `VolumeArrivalSignalTests` |
| `BlockWriter.Hooks._rowCaptured`, `_completeAccessTaken` | Per writer; set before work, no reset. | `BlockWriterDisposalRaceTests`; `BlockWriterCompleteDisposalRaceTests`; `JournalMutatorMetadataDisposalRaceTests` |
| `BlockWriter.Hooks._beforePostingAppend` | Per writer; before a posting is appended for a row whose name is changing, with block access held. Not reached until the posting base exists, so a scan never calls it. | `PostingDeltaAppendTests` |
| `BlockWriter.Hooks._afterSequencePublished` (instrumented builds only) | Per writer; after a row write stores the sequence and before its first column store, with block access held. | `FileEntryIncarnationTests` |
| `JournalMutator.Hooks._beforeModificationPath` | Per mutator; after the metadata writer scope ends, before handle and path reads, with the batch access held. Set before application, release gates in finally and drain application before cleanup; no global reset. | `JournalMutatorMetadataDisposalRaceTests.ModificationPath_RacingDispose_KeepsTheViewMapped_Issue850` |
| `JournalMutator` delete-pending detector (`new JournalMutator(writer, isDeletePendingRename: ...)`) | Per mutator; optional `DeletePendingRenameDetector` injected at construction, defaulting to `$Extend\$Deleted` under root record 5; no global reset. | `JournalMutatorTests.DeletePending_InjectedDetectorSeam_ClassifiesOrdinaryRenameAsDeletePending` |
| `BlockFile.Hooks` (`_disposeStarted`, `_freedRowCheckpoint`, `_viewReleased`, `_flushRangeBytes`, `_flushViewRange`, `_synchronizeViewRange`, `_flushFile`, `_trimViewRange`, `_pauseMilliseconds`, `_spinOnce`) | Per block; set before work, ends with the block. | `BlockFileFlushDisposalRaceTests`; `BlockFileRangedFlushTests`; the writer race classes |
| `RootBlockRelease.Hooks` (`_releaseStarted`, `_readerAdmitted`, `OutstandingBorrowCount`) | Per release object; count read under `_gate`. | `RootBlockTests`; `FileIndexBlockReleaseTests`; `FileIndexDisposeCancelsQueryTests`; `SnapshotBorrowTests`; `FileIndexPublicationTests` |
| `DeletedChildLinks.Observations` (`_descendantsVisited`, `_siblingsExamined`) | Per links object; accumulates, no reset. | `DeletedChildLinksTests`; `JournalMutatorFreedRowTests` |
| `WalkProducer.HandoffWaiting`, `HandoffPublished`, `BeforeMoveNext` | Per producer; `init` properties forwarded at construction to `WalkScheduler` (the first two) and `WalkDirectoryReader` (`BeforeMoveNext`); set before the walk, no reset. | `WalkProducerHookTests`; `WalkProducerHookTests.Handoff`; `WalkProducerTests` (the `BeforeMoveNext` cases) |
| `DirectoryPathPolicy._caseSensitiveOverride` | Process-global static; null selects the platform default (case sensitive off Windows); each test class resets it to null in `Cleanup` and carries class-level `[DoNotParallelize]`. | `CacheDirectoryNamingTests`; `PostingFindTests`; `RootKeyTests` |
| `NativeMftRecordReader.NativeReadCalls`, `NativeBytesRead`, `TotalRecords` | Per reader; the two counters add once per native read call (not per row) and are never reset, `TotalRecords` is read-only from open. Counted rather than summed through the process-global `MFTLibNative.Hooks._readMftInlineContent`, which would add process-global state to tests that are per instance. | `InlineContentReaderStateTests` (all partials); `TestSupport/InlineContentDump.cs` |

## Query test instrumentation

`BlockFile.NameRegionAccessCount` (counting accesses to the name-entry, bucket, byte-pool and posting regions), `BlockFile.ChainLinkVisitCount`, `SubtreeMembership.ParentReads`, and the trailing optional `Action? checkpointObserver = null` parameter on `NamePool.TryFindOrdinal`, `NamePool.WalkChain`, `NamePool.ChainWalker`, `NameQueryMatches`, `PostingCandidates` and `ScanCheckpoint` are compiled only when `-p:QueryTestInstrumentation=true` defines `QUERY_TEST_INSTRUMENTATION` on `MFTLib` and `MFTLib.Tests`. All seven managed projects redirect their restore and build outputs under `artifacts/query-tests/<Project>/` (or `<MFTLibSmokeArtifactsDirectory>/query-tests/<Project>/`) and reuse the existing native build output read-only.
Set `MFTLibSmokeArtifactsDirectory` outside all managed project directories so ordinary builds do not compile generated sources from the instrumented build.

The three counters use plain non-atomic increments on instance fields and are exact only when one thread drives the inspected block or `SubtreeMembership`; parallel partitions race on them, and no production decision reads them. Checkpoint observers are per-call delegates invoked immediately before `CancellationToken.ThrowIfCancellationRequested()` at the existing 4096-step cadences. Neither mechanism uses process-global state, so `[TestCategory("QueryInstrumentation")]` fixtures stay eligible for parallel execution and need no cleanup resets.

The instrumented build also exposes the instance-local `SubtreeMembership.BeforeKnownPublication` observer between the `inside` and `known` stores. The publication-order test holds the first writer there while a concurrent reader queries the same row; the reader may publish the verdict itself, so only the first writer waits.

`BlockWriter.Hooks._afterSequencePublished` sits on the per-row scan path, so it and its call exist only under `QUERY_TEST_INSTRUMENTATION`: a shipping build runs nothing per scanned row for it.

Run the companion lane from the repository root after building the native library:

```bash
pwsh -NoProfile -File scripts/test-query-instrumentation.ps1  # Windows
bash scripts/coverage-linux.sh --query-instrumentation-only --release-native # Linux Release
bash scripts/coverage-linux.sh --query-instrumentation-only                  # Linux after coverage
```

The runner executes the locked restore and test pair without Coverlet:

```text
dotnet restore MFTLib.Tests/MFTLib.Tests.csproj --locked-mode P
dotnet test MFTLib.Tests/MFTLib.Tests.csproj --no-restore P -p:CollectCoverage=false --filter "TestCategory=QueryInstrumentation" --environment MFTLIB_EXPECT_QUERY_TESTS=1 --results-directory REPORT --logger "trx;LogFileName=query-instrumentation.trx"
```

`P` includes `-p:QueryTestInstrumentation=true`. Windows adds `-p:Platform=x64 -p:Configuration=Release` and uses `MFTLib.Tests/coverage-report`. Linux passes `MFTLIB_EXPECT_QUERY_TESTS=1` as an environment prefix instead of `--environment`, uses `coverage-report`, and sets `Configuration` and `MFTLibNativeLinuxFlavor` to `Release` with `--release-native`, or `Debug` and `Coverage` respectively without it.

`QueryInstrumentationTests.QueryInstrumentationSentinel_MatchesExpectedBuildFlavour` is always compiled in `TestCategory("QueryInstrumentation")`: when `MFTLIB_EXPECT_QUERY_TESTS` is `1` it fails if `QUERY_TEST_INSTRUMENTATION` is absent, exercises positive single-thread deltas on all three counters plus a live observer callback against the loaded library, and verifies that `QueryInstrumentationMetadata` rejects the instrumented `MFTLib.dll`; when `MFTLIB_EXPECT_QUERY_TESTS` is unset or `0` (set explicitly in ordinary CI) it requires the symbol to be absent and verifies that both the loaded shipping `MFTLib.dll` and the recorded pre-Coverlet copy pass `QueryInstrumentationMetadata`.

## Direct sample algorithm observations

`SampleProgram.Direct` keeps only per-call observation callbacks that cannot be replaced by row-enumeration cancellation or returned results:
- `DuplicateNameSieve.Find(..., Action<int>? resultAssembledForTest = null, Action<int>? nameMaterializedForTest = null)` in `SampleProgram.Direct/DuplicateNameSieve.cs`: `nameMaterializedForTest` counts candidate names materialized after the hash passes in `DirectDuplicateNameSieveTests.cs:Find_TwentyThousandUniqueNames_ProducesNoGroupsAndMaterializesAtMostOnePercentOfNames`, because unique names return an empty group list; `resultAssembledForTest` triggers cancellation between completed duplicate groups after row enumeration has already finished in `DirectDuplicateNameSieveTests.cs:Find_CancellationDuringResultAssembly_StopsBeforeMoreWorkOrReturn`. Bitmap capacity always comes from `SieveBitmap.ComputeBucketCount(LiveRowCount(index))`; collision tests construct colliding input names for that natural capacity.
- `LargestFiles.Find(..., Action<int>? resultAssembledForTest = null)` in `SampleProgram.Direct/LargestFiles.cs`: triggers cancellation while draining the bounded heap into final output after row enumeration has finished in `DirectLargestFilesTests.cs:Largest_CancellationDuringResultAssembly_StopsBeforeMoreWorkOrReturn`. Each callback is invocation-local, runs synchronously on the caller's thread after the snapshot borrow has been released, and needs no reset or `[DoNotParallelize]`.

## Object lifetime

Parallel classes allocate concurrently, so a garbage collection can land at any
point in a test. A test that asserts on a side effect a finalizable object
controls (a delete-on-close block file existing, a mapping open, a release
started, a retired file present) must hold a strong reference to that object
through the assertion: keep it in a local and end with `GC.KeepAlive(local)`
after the last assertion, because the Release JIT treats a local as dead after
its last use. Reading a block path or `ReleaseState` through a helper or an
unstored property read holds nothing. `[DoNotParallelize]` does not help: the
hazard is object lifetime, not shared state. The finalizer's own behavior is
tested by dropping the reference in a `NoInlining` helper, then
`GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();`.
