using System.ComponentModel;
using System.Runtime.InteropServices;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public sealed class BlockFileRangedFlushTests : IDisposable
{
    static readonly DateTime Moment = new(2026, 9, 2, 8, 0, 0, DateTimeKind.Utc);

    static readonly RowColumns RootColumns = new(
        ParentRow: 0,
        Flags: RowFlags.InUse | RowFlags.Directory,
        Attributes: 16,
        Size: 0,
        ModifiedTicks: Moment.Ticks,
        SequenceNumber: 0);

    TempDirectory _directory = null!;
    string _blockPath = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        _directory = new TempDirectory("mftlib-ranged-flush");
        _blockPath = Path.Combine(_directory.Path, "T-000000000BADF00D.mlix");
    }

    public void Dispose() => _directory.Dispose();

    [TestMethod]
    public void Flush_ViewLargerThanOneRange_ReportsEachRangeEndInOrder()
    {
        using var block = TestBlocks.Create(_blockPath);
        var rangeBytes = (long)Environment.SystemPageSize;
        Assert.IsGreaterThan(2 * rangeBytes, block.Length, "The block must span more than two ranges.");
        block.Hooks._flushRangeBytes = rangeBytes;
        var expected = new List<long>();
        for (var end = rangeBytes; end < block.Length; end += rangeBytes)
        {
            expected.Add(end);
        }

        expected.Add(block.Length);
        var reported = new List<long>();

        block.Flush(reported.Add);

        Assert.AreSequenceEqual(expected, reported);
        Assert.AreEqual(block.Length, reported[^1]);
    }

    [TestMethod]
    public void Flush_ViewSmallerThanOneRange_ReportsOnceWithTheViewLength()
    {
        using var block = TestBlocks.Create(_blockPath);
        var reported = new List<long>();

        block.Flush(reported.Add);

        Assert.AreSequenceEqual([block.Length], reported);
    }

    [TestMethod]
    public void Flush_NullCallback_Flushes()
    {
        using (var block = TestBlocks.Create(_blockPath))
        {
            block.Hooks._flushRangeBytes = Environment.SystemPageSize;
            new BlockWriter(block).TryWriteRow(0, "root", RootColumns);
            block.Flush(null);
        }

        using var reopened = new FileStream(_blockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[reopened.Length];
        reopened.ReadExactly(bytes);
        Assert.AreEqual(BlockLayout.Magic, BitConverter.ToUInt32(bytes, 0));
        Assert.AreEqual("root", System.Text.Encoding.ASCII.GetString(bytes, (int)BlockLayout.NamePoolOffset(64, 64, BlockLayout.ComputeDeltaCapacity(64), 0), 4));
    }

    [TestMethod]
    public void Flush_AfterDispose_Throws()
    {
        var block = TestBlocks.Create(_blockPath);
        block.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => block.Flush(null));
    }

    [TestMethod]
    public void Complete_PassesTheCallbackToTheFlush()
    {
        using var block = TestBlocks.Create(_blockPath);
        var writer = new BlockWriter(block);
        writer.TryWriteRow(0, "", RootColumns);
        var reported = new List<long>();

        writer.Complete(Moment, reported.Add, cancellationToken: TestContext.CancellationToken);

        Assert.AreEqual(block.Length, reported[^1]);
        Assert.IsTrue(block.Header.IsComplete);
    }

    [TestMethod]
    public void Flush_CallbackThrows_PropagatesAndLeavesTheBlockUsable()
    {
        using var block = TestBlocks.Create(_blockPath);
        block.Hooks._flushRangeBytes = Environment.SystemPageSize;
        var thrown = CaptureException(block, _ => throw new InvalidOperationException("callback"));

        Assert.IsInstanceOfType<InvalidOperationException>(thrown);
        var reported = new List<long>();
        block.Flush(reported.Add);
        Assert.AreEqual(block.Length, reported[^1]);
        new BlockWriter(block).TryWriteRow(0, "", RootColumns);
    }

    [TestMethod]
    public void FlushViewWithRetry_LockViolationThatClears_IsRetriedAndSucceeds()
    {
        using var block = TestBlocks.Create(_blockPath);
        var results = new Queue<int>([33, 33, 0]);
        var attempts = 0;
        var pauses = new List<int>();
        block.Hooks._flushViewRange = (_, _) =>
        {
            attempts++;
            return results.Dequeue();
        };
        block.Hooks._pauseMilliseconds = pauses.Add;
        block.Hooks._spinOnce = static (ref _) => { };

        block.FlushViewWithRetry(0, block.Length);

        Assert.AreEqual(3, attempts);
        Assert.AreSequenceEqual([1], pauses);
    }

    [TestMethod]
    public void FlushViewWithRetry_DifferentError_ThrowsAtOnce()
    {
        using var block = TestBlocks.Create(_blockPath);
        var attempts = 0;
        var pauses = 0;
        block.Hooks._flushViewRange = (_, _) =>
        {
            attempts++;
            return 5;
        };
        block.Hooks._pauseMilliseconds = _ => pauses++;

        var thrown = (Win32Exception)CaptureRetryException(block)!;

        Assert.AreEqual(5, thrown.NativeErrorCode);
        Assert.AreEqual(1, attempts);
        Assert.AreEqual(0, pauses);
    }

    [TestMethod]
    public void FlushViewWithRetry_LockViolationForever_IsBounded()
    {
        using var block = TestBlocks.Create(_blockPath);
        var attempts = 0;
        var pauses = new List<int>();
        block.Hooks._flushViewRange = (_, _) =>
        {
            attempts++;
            return 33;
        };
        block.Hooks._pauseMilliseconds = pauses.Add;
        block.Hooks._spinOnce = static (ref _) => { };

        var thrown = (Win32Exception)CaptureRetryException(block)!;

        Assert.AreEqual(33, thrown.NativeErrorCode);
        Assert.AreEqual(1 + (15 * 20), attempts);
        Assert.AreSequenceEqual([.. Enumerable.Range(0, 15).Select(wait => 1 << wait)], pauses);
    }

    [TestMethod]
    public void FlushViewWithRetry_LockViolationThenDifferentError_ThrowsWithoutSpinningAfterIt()
    {
        using var block = TestBlocks.Create(_blockPath);
        var results = new Queue<int>([33, 33, 5]);
        var spins = 0;
        var pauses = new List<int>();
        block.Hooks._flushViewRange = (_, _) => results.Dequeue();
        block.Hooks._pauseMilliseconds = pauses.Add;
        block.Hooks._spinOnce = (ref _) => spins++;

        var thrown = (Win32Exception)CaptureRetryException(block)!;

        Assert.AreEqual(5, thrown.NativeErrorCode);
        Assert.AreEqual(1, spins, "One spin follows the retry that still failed with 33, none follows the 5.");
        Assert.AreSequenceEqual([1], pauses);
    }

    [TestMethod]
    public void FlushRange_WindowsHostInput_UsesTheWindowsFlushArm()
    {
        using var block = TestBlocks.Create(_blockPath);
        var ranges = new List<(long Start, long End)>();
        block.Hooks._flushViewRange = (start, end) =>
        {
            ranges.Add((start, end));
            return 0;
        };
        block.Hooks._synchronizeViewRange = (_, _, _) => throw new InvalidOperationException("wrong flush arm");

        block.FlushRange(3, 17, isWindows: true, OSPlatform.Create("UNRECOGNIZED"));

        Assert.AreSequenceEqual([(3L, 17L)], ranges);
    }

    [TestMethod]
    [DataRow("LINUX", 6)]
    [DataRow("OSX", 0x12)]
    public void FlushRange_UnixHostInput_UsesTheSynchronizeArm(string platform, int expectedFlag)
    {
        using var block = TestBlocks.Create(_blockPath);
        var calls = new List<(long Start, long End, int Flag)>();
        block.Hooks._flushViewRange = (_, _) => throw new InvalidOperationException("wrong flush arm");
        block.Hooks._synchronizeViewRange = (start, end, flag) =>
        {
            calls.Add((start, end, flag));
            return 0;
        };
        var pageBytes = (long)Environment.SystemPageSize;

        block.FlushRange(pageBytes + 7, pageBytes + 100, isWindows: false, OSPlatform.Create(platform));

        Assert.AreSequenceEqual([(pageBytes, pageBytes + 100, expectedFlag)], calls);
    }

    [TestMethod]
    public void ClassifyPlatform_OnlyLinuxAndMacOsAreRecognized()
    {
        Assert.AreEqual(OSPlatform.Linux, BlockFile.ClassifyPlatform(isLinux: true, isMacOs: false));
        Assert.AreEqual(OSPlatform.OSX, BlockFile.ClassifyPlatform(isLinux: false, isMacOs: true));
        var other = BlockFile.ClassifyPlatform(isLinux: false, isMacOs: false);
        Assert.AreNotEqual(OSPlatform.Linux, other);
        Assert.AreNotEqual(OSPlatform.OSX, other);
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => Libc.SelectSynchronousFlag(other));
    }

    [TestMethod]
    public void SelectSynchronousFlag_ChoosesThePlatformValueAndRefusesOthers()
    {
        Assert.AreEqual(6, Libc.SelectSynchronousFlag(OSPlatform.Linux));
        Assert.AreEqual(0x12, Libc.SelectSynchronousFlag(OSPlatform.OSX));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => Libc.SelectSynchronousFlag(OSPlatform.Windows));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => Libc.SelectSynchronousFlag(OSPlatform.FreeBSD));
    }

    [TestMethod]
    [DataRow("LINUX", 6)]
    [DataRow("OSX", 0x12)]
    public void SynchronizeRange_UnalignedStart_SynchronizesFromItsPageBoundaryWithThePlatformFlag(
        string platform, int expectedFlag)
    {
        using var block = TestBlocks.Create(_blockPath);
        var pageBytes = Environment.SystemPageSize;
        var calls = new List<(long Start, long End, int Flag)>();
        block.Hooks._synchronizeViewRange = (start, end, flag) =>
        {
            calls.Add((start, end, flag));
            return 0;
        };

        block.SynchronizeRange(pageBytes + 7, pageBytes + 100, OSPlatform.Create(platform));

        Assert.AreSequenceEqual([((long)pageBytes, (long)pageBytes + 100, expectedFlag)], calls);
    }

    [TestMethod]
    public void SynchronizeRange_CallFails_ThrowsWithTheErrno()
    {
        using var block = TestBlocks.Create(_blockPath);
        block.Hooks._synchronizeViewRange = (_, _, _) => 5;

        IOException? thrown = null;
        try
        {
            block.SynchronizeRange(0, block.Length, OSPlatform.Linux);
        }
        catch (IOException exception)
        {
            thrown = exception;
        }

        Assert.IsNotNull(thrown, "a failed msync throws");
        Assert.AreEqual("msync failed with errno 5.", thrown.Message);
    }

    static Exception? CaptureRetryException(BlockFile block)
    {
        try
        {
            block.FlushViewWithRetry(0, block.Length);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    static Exception? CaptureException(BlockFile block, Action<long> callback)
    {
        try
        {
            block.Flush(callback);
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }
}
