using MFTLib.Index;
using MFTLibTestExtensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The scripted watch source is a public test double that consumer test assemblies volume, so its
///     scripting surface is pinned here directly, without an index.
/// </summary>
[TestClass]
public partial class ScriptedWatchSourceTests
{
    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    static IndexWatchTarget Target(char driveLetter, ulong journalIdentifier = 7, long nextUsn = 100) =>
        new(driveLetter, new UsnJournalCursor(journalIdentifier, nextUsn));

    Task<ScriptedVolumeWatch> StartAsync(ScriptedWatchSource source, IndexWatchTarget target) =>
        source.StartAsync(target, Token);

    static IAsyncEnumerator<WatchStreamItem> Read(ScriptedVolumeWatch watch, CancellationToken cancellationToken) =>
        watch.ReadAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);

    [TestMethod]
    public async Task StartAsync_RecordsEachStartAndHandsOutAWatchForTheVolume()
    {
        var source = new ScriptedWatchSource();

        var watch = await StartAsync(source, Target('t', 9, 250));

        Assert.AreEqual(new ScriptedWatchStart('t', new SyntheticJournalCursor(9, 250)), source.Starts.Single());
        Assert.AreEqual(new SyntheticJournalCursor(9, 250), source.Starts.Single().Cursor);
        Assert.AreSame(watch, source.Watches.Single());
        Assert.AreSame(watch, source.WatchFor('T'));
        Assert.AreEqual('t', watch.Volume);
        Assert.IsFalse(watch.ReadStarted);
    }

    [TestMethod]
    public async Task CatchUpOnStart_QueuesTheCaughtUpMarkerBeforeAnythingElse()
    {
        var source = new ScriptedWatchSource { CatchUpOnStart = true };
        var watch = await StartAsync(source, Target('T'));

        await using var enumerator = Read(watch, Token);

        Assert.IsTrue(await enumerator.MoveNextAsync());
        Assert.IsInstanceOfType<VolumeCaughtUp>(enumerator.Current);
        Assert.IsTrue(watch.ReadStarted);
    }

    [TestMethod]
    public async Task CatchUpOnStart_DefaultsToOffSoTheWatchYieldsNothingUntilScripted()
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));
        await using var enumerator = Read(watch, Token);

        var pending = enumerator.MoveNextAsync().AsTask();
        Assert.IsFalse(pending.IsCompleted, "nothing is yielded until the test scripts it");

        var published = watch.PublishCaughtUpAsync(TestContext.CancellationToken);

        Assert.IsTrue(await pending.WaitAsync(Token));
        Assert.IsInstanceOfType<VolumeCaughtUp>(enumerator.Current);
        var next = enumerator.MoveNextAsync().AsTask();
        await published.WaitAsync(Token);
        watch.End();
        Assert.IsFalse(await next.WaitAsync(Token));
    }

    [TestMethod]
    public async Task StartFailure_ThrowsOnEveryStartItReturnsAnExceptionFor()
    {
        var failure = new IOException("volume U is gone");
        var source = new ScriptedWatchSource { StartFailure = letter => letter == 'U' ? failure : null };

        var first = await Assert.ThrowsExactlyAsync<IOException>(() => StartAsync(source, Target('U')));
        var second = await Assert.ThrowsExactlyAsync<IOException>(() => StartAsync(source, Target('U')));
        await StartAsync(source, Target('T'));

        Assert.AreSame(failure, first);
        Assert.AreSame(failure, second);
        Assert.AreSequenceEqual(['U', 'U', 'T'], [.. source.Starts.Select(start => start.Volume)], "failed starts are still recorded");
        Assert.HasCount(1, source.Watches, "only the successful start handed out a watch");
    }

    [TestMethod]
    public async Task FailNextStart_FailsOneStartAndThenRecovers()
    {
        var source = new ScriptedWatchSource();
        source.FailNextStart(new IOException("once"));

        await Assert.ThrowsExactlyAsync<IOException>(() => StartAsync(source, Target('T')));
        var watch = await StartAsync(source, Target('T'));

        Assert.IsNotNull(watch);
        Assert.HasCount(2, source.Starts);
    }

    [TestMethod]
    public async Task FailNextStartFor_FailsOnlyTheNamedVolume()
    {
        var source = new ScriptedWatchSource();
        source.FailNextStartFor('u', new IOException("U only"));

        await StartAsync(source, Target('T'));
        await Assert.ThrowsExactlyAsync<IOException>(() => StartAsync(source, Target('U')));
        await StartAsync(source, Target('U'));

        Assert.HasCount(2, source.Watches);
    }

    [TestMethod]
    public async Task WaitForStartAsync_CompletesWithTheWatchHandedOutForTheVolumeLater()
    {
        var source = new ScriptedWatchSource();
        var waiting = source.WaitForStartAsync('T', 1, Token);
        await StartAsync(source, Target('U'));

        Assert.IsFalse(waiting.IsCompleted, "a start of another volume does not satisfy the wait");

        var started = await StartAsync(source, Target('T'));

        Assert.AreSame(started, await waiting.WaitAsync(Token));
    }

    [TestMethod]
    public async Task WaitForStartAsync_ACallAfterTheStart_IsSatisfiedAtOnce()
    {
        var source = new ScriptedWatchSource();
        var started = await StartAsync(source, Target('T'));

        var waiting = source.WaitForStartAsync('t', 1, Token);

        Assert.IsTrue(waiting.IsCompleted, "a start that happened before the call must not be missed");
        Assert.AreSame(started, await waiting);
    }

    [TestMethod]
    public async Task WaitForStartAsync_TheNthStartOfAVolumeIsTheNthWatchHandedOutForIt()
    {
        var source = new ScriptedWatchSource();
        var first = await StartAsync(source, Target('T'));
        await StartAsync(source, Target('U'));
        var secondWait = source.WaitForStartAsync('T', 2, Token);
        var thirdWait = source.WaitForStartAsync('T', 3, Token);
        Assert.AreSame(first, await source.WaitForStartAsync('T', 1, Token));
        Assert.IsFalse(secondWait.IsCompleted, "the volume was started once, not twice");

        await first.DisposeWatchAsync();
        var second = await StartAsync(source, Target('T'));

        Assert.AreSame(second, await secondWait.WaitAsync(Token));
        Assert.IsFalse(thirdWait.IsCompleted);
        Assert.AreSame(second, await source.WaitForStartAsync('T', 2, Token));
        await second.DisposeWatchAsync();
        var third = await StartAsync(source, Target('T'));
        Assert.AreSame(third, await thirdWait.WaitAsync(Token));
    }

    [TestMethod]
    public async Task WaitForStartAsync_AFailedStartHandsOutNoWatchAndIsNotCounted()
    {
        var source = new ScriptedWatchSource();
        source.FailNextStart(new IOException("refused"));
        await Assert.ThrowsExactlyAsync<IOException>(() => StartAsync(source, Target('T')));
        var waiting = source.WaitForStartAsync('T', 1, Token);
        Assert.IsFalse(waiting.IsCompleted);

        var started = await StartAsync(source, Target('T'));

        Assert.AreSame(started, await waiting.WaitAsync(Token));
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    public void WaitForStartAsync_AStartNumberBelowOne_IsRejected(int startNumber)
    {
        var source = new ScriptedWatchSource();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => source.WaitForStartAsync('T', startNumber, Token));
    }

    [TestMethod]
    public async Task WaitForStartAsync_EndsWithCancellationWhenTheTokenIsCancelled()
    {
        var source = new ScriptedWatchSource();
        using var cancellation = new CancellationTokenSource();
        var waiting = source.WaitForStartAsync('T', 1, cancellation.Token);

        await cancellation.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => waiting);
    }

    [TestMethod]
    public async Task StartAsync_RefusesASecondStartWhileTheVolumesWatchIsStillRunning()
    {
        var source = new ScriptedWatchSource();
        var first = await StartAsync(source, Target('T'));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => StartAsync(source, Target('T')));
        await StartAsync(source, Target('U'));
        await first.DisposeWatchAsync();
        var second = await StartAsync(source, Target('T'));

        Assert.AreNotSame(first, second);
        Assert.AreSame(second, source.WatchFor('T'));
    }

    [TestMethod]
    public async Task DisposeAsync_ThrowsOnTheSecondDisposalAndCountsBoth()
    {
        var source = new ScriptedWatchSource();
        var watch = await StartAsync(source, Target('T'));

        await watch.DisposeWatchAsync();
        await watch.Disposed.WaitAsync(Token);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await watch.DisposeWatchAsync());
        Assert.AreEqual(2, watch.DisposeCount);
    }
}
