using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32.SafeHandles;

namespace MFTLib.Tests.Index;

/// <summary>The directory handle a block's by-id opens share: opened once, confirmed, replaced when dead, closed on release.</summary>
[TestClass]
[DoNotParallelize]
[OSCondition(OperatingSystems.Windows)]
[TestCategory("OsSpecific")]
[SupportedOSPlatform("windows")]
public sealed class VolumeReferenceTests : IAsyncDisposable
{
    const int ErrorPathNotFound = 3;
    const int ErrorFileInvalid = 1006;
    const int ConcurrentOpeners = 4;

    readonly TempFile _file = new("mftlib-volume-reference", create: false);
    readonly List<SafeFileHandle> _references = [];
    readonly Barrier _allOpened = new(ConcurrentOpeners);
    MftEntryScope _scope = null!;

    public TestContext TestContext { get; set; } = null!;

    [TestInitialize]
    public void Initialize()
    {
        File.WriteAllText(_file.Path, "shared");
        _scope = new MftEntryScope(_file.Path);
        var realCreate = Kernel32.Hooks._createFile;
        Kernel32.Hooks._createFile = (path, access, share, security, disposition, flags, template) =>
        {
            var handle = realCreate(path, access, share, security, disposition, flags, template);
            lock (_references)
            {
                _references.Add(handle);
            }

            return handle;
        };
    }

    [TestCleanup]
    public void Cleanup() => Kernel32.Hooks.ResetToDefaults();

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync();
        _file.Dispose();
        _allOpened.Dispose();
    }

    [TestMethod]
    public void ManyOpens_OpenTheReferenceOnce()
    {
        for (var open = 0; open < 5; open++)
        {
            AssertOpens();
        }

        Assert.HasCount(1, _references);
        Assert.IsFalse(_references[0].IsClosed);
    }

    [TestMethod]
    public async Task ReleasingTheBlock_ClosesTheReferenceAndRefusesLaterOpens()
    {
        AssertOpens();

        await _scope.DisposeAsync();

        Assert.IsTrue(_references.Single().IsClosed);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _scope.Entry.OpenStream(FileAccess.Read));
        Assert.HasCount(1, _references);
    }

    [TestMethod]
    public void ReleaseDuringTheFirstOpen_ReportsTheReleasedEntryAndClosesTheHandle()
    {
        var recordingCreate = Kernel32.Hooks._createFile;
        Kernel32.Hooks._createFile = (path, access, share, security, disposition, flags, template) =>
        {
            _scope.ReleaseUnborrowed();
            return recordingCreate(path, access, share, security, disposition, flags, template);
        };

        var failure = Assert.ThrowsExactly<ObjectDisposedException>(() => _scope.Entry.OpenStream(FileAccess.Read));

        Assert.Contains("released root block", failure.Message);
        Assert.IsTrue(_references.Single().IsClosed);
    }

    [TestMethod]
    public void FailedReferenceOpen_IsNotKept()
    {
        var recordingCreate = Kernel32.Hooks._createFile;
        Kernel32.Hooks._createFile = (_, _, _, _, _, _, _) =>
        {
            Marshal.SetLastPInvokeError(ErrorPathNotFound);
            return new SafeFileHandle(new IntPtr(-1), true);
        };
        var failure = Assert.ThrowsExactly<IOException>(() => _scope.Entry.OpenStream(FileAccess.Read));
        Assert.AreEqual(unchecked((int)0x80070000) | ErrorPathNotFound, failure.HResult);
        Assert.IsNull(_scope.Reference.Current);

        Kernel32.Hooks._createFile = recordingCreate;
        AssertOpens();
    }

    [TestMethod]
    public void ReferenceOnAnotherVolume_IsRefusedBeforeAnyFileOpensAndNotKept()
    {
        var realOpen = Kernel32.Hooks._openFileById;
        var fileOpens = 0;
        Kernel32.Hooks._openFileById = (reference, fileId, access, flags) =>
        {
            fileOpens++;
            return realOpen(reference, fileId, access, flags);
        };
        AnswerWrongSerials();

        var failure = Assert.ThrowsExactly<IOException>(() => _scope.Entry.OpenStream(FileAccess.Read));

        Assert.Contains("expected serial", failure.Message);
        Assert.AreEqual(0, fileOpens);
        Assert.IsTrue(_references.Single().IsClosed);
        Kernel32.Hooks._readVolumeSerialByHandle = HandleBoundFile.TryReadVolumeSerial;
        AssertOpens();
    }

    [TestMethod]
    public async Task ConcurrentFirstUse_KeepsOneReferenceAndClosesTheOthers()
    {
        var recordingCreate = Kernel32.Hooks._createFile;
        Kernel32.Hooks._createFile = (path, access, share, security, disposition, flags, template) =>
        {
            var handle = recordingCreate(path, access, share, security, disposition, flags, template);
            _allOpened.SignalAndWait(TestContext.CancellationToken);
            return handle;
        };

        await Task.WhenAll(Enumerable.Range(0, ConcurrentOpeners).Select(_ => Task.Factory.StartNew(AssertOpens,
            TestContext.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));

        Assert.HasCount(ConcurrentOpeners, _references);
        Assert.AreEqual(1, _references.Count(handle => !handle.IsClosed));
        AssertOpens();
        Assert.HasCount(ConcurrentOpeners, _references);
    }

    [TestMethod]
    public async Task DeadReference_IsReplacedOnceAndBothCloseOnRelease()
    {
        AssertOpens();
        FailOpensThrough(_references[0]);

        AssertOpens();
        AssertOpens();

        Assert.HasCount(2, _references);
        await _scope.DisposeAsync();
        Assert.IsTrue(_references.TrueForAll(handle => handle.IsClosed));
    }

    [TestMethod]
    public void DeadReference_WhenAnotherVolumeTookThePath_IsRefused()
    {
        AssertOpens();
        FailOpensThrough(_references[0]);
        AnswerWrongSerials();

        var failure = Assert.ThrowsExactly<IOException>(() => _scope.Entry.OpenStream(FileAccess.Read));

        Assert.Contains("expected serial", failure.Message);
        Assert.HasCount(2, _references);
        Assert.IsTrue(_references[1].IsClosed);
    }

    [TestMethod]
    public void UnlistedErrorWhileTheReferenceIsAlive_IsReportedWithoutReopeningIt()
    {
        AssertOpens();
        Kernel32.Hooks._openFileById = (_, _, _, _) => Refused();

        var failure = Assert.ThrowsExactly<IOException>(() => _scope.Entry.OpenStream(FileAccess.Read));

        Assert.AreEqual(unchecked((int)0x80070000) | ErrorFileInvalid, failure.HResult);
        Assert.HasCount(1, _references);
        Assert.IsFalse(_references[0].IsClosed);
    }

    [TestMethod]
    public void FailureAboutTheFile_ReadsNoSerialAndDoesNotReopenTheReference()
    {
        AssertOpens();
        File.Delete(_file.Path);
        Kernel32.Hooks._readVolumeSerialByHandle = (_, out _) =>
            throw new AssertFailedException("An error about the file needs no check of the shared handle.");

        Assert.ThrowsExactly<FileNotFoundException>(() => _scope.Entry.OpenStream(FileAccess.Read));

        Assert.HasCount(1, _references);
    }

    void AssertOpens()
    {
        using var stream = _scope.Entry.OpenStream(FileAccess.Read, preserveLastAccess: true);
        Assert.AreEqual("shared".Length, stream.Length);
    }

    static void FailOpensThrough(SafeFileHandle dead)
    {
        var realOpen = Kernel32.Hooks._openFileById;
        Kernel32.Hooks._openFileById = (reference, fileId, access, flags) =>
            ReferenceEquals(reference, dead) ? Refused() : realOpen(reference, fileId, access, flags);
        Kernel32.Hooks._readVolumeSerialByHandle = (handle, out serial) =>
        {
            serial = 0;
            return !ReferenceEquals(handle, dead) && HandleBoundFile.TryReadVolumeSerial(handle, out serial);
        };
    }

    static SafeFileHandle Refused()
    {
        Marshal.SetLastPInvokeError(ErrorFileInvalid);
        return new SafeFileHandle(new IntPtr(-1), true);
    }

    static void AnswerWrongSerials() =>
        Kernel32.Hooks._readVolumeSerialByHandle = (handle, out serial) =>
        {
            var read = HandleBoundFile.TryReadVolumeSerial(handle, out serial);
            serial ^= 1;
            return read;
        };
}
