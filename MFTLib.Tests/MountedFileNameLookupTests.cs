using System.Buffers.Binary;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The file name lookup of a watch, which asks the mounted file system for each record
///     (<c>FSCTL_GET_NTFS_FILE_RECORD</c>): a synthetic volume answers the control codes, so the cases a live volume
///     shows only by chance are exact here.
/// </summary>
[TestClass]
[DoNotParallelize]
[OSCondition(OperatingSystems.Windows)]
[TestCategory("OsSpecific")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class MountedFileNameLookupTests
{
    const int BaseRecord = ExtensionNameFixture.BaseRecordNumber;
    const ushort BaseSequence = ExtensionNameFixture.BaseSequenceNumber;

    [TestCleanup]
    public void Cleanup() => NativeTestHooks.NativeResetTestState();

    [TestMethod]
    public void Lookup_RecordInUse_AsksOnlyForTheWantedRecordsAndReturnsTheirNames()
    {
        using var volume = new MountedMftFake(MftDumpFixture.Standard());

        var answers = Read((7, 1), (9, 1));

        Assert.AreEqual(new FileNameResolution(7, 1, FileNameLookupOutcome.Resolved, 6, "Notes.txt"), answers[0]);
        Assert.AreEqual(new FileNameResolution(9, 1, FileNameLookupOutcome.Resolved, 8, "leaf.txt"), answers[1]);
        Assert.AreSequenceEqual([7L, 9L], volume.Queried, "record 8 lies between them and costs no call");
    }

    [TestMethod]
    public void Lookup_RecordNotInUse_IsSupersededAndNeverTakesTheLowerRecordsName()
    {
        var records = MftDumpFixture.StandardRecords();
        records[8] = records[8] with { InUse = false };
        using var volume = new MountedMftFake(MftDumpFixture.Build(MountedMftFake.RecordSize, 16, records));

        // Record 7 answers for 8 and carries the same sequence number, so only its record number tells them apart.
        var answers = Read((8, 1), (9, 1), (12, 1));

        Assert.AreEqual(FileNameLookupOutcome.Superseded, answers[0].Outcome);
        Assert.AreEqual("leaf.txt", answers[1].Name);
        Assert.AreEqual(FileNameLookupOutcome.Superseded, answers[2].Outcome, "a slot that was never written");
    }

    [TestMethod]
    public void Lookup_RecordReusedWithAnotherSequenceNumber_IsSuperseded()
    {
        using var volume = new MountedMftFake(MftDumpFixture.Standard());

        Assert.AreEqual(FileNameLookupOutcome.Superseded, Read((7, 2)).Single().Outcome);
    }

    [TestMethod]
    public void Lookup_RecordPastTheEndOfTheMft_IsSupersededWithoutACall()
    {
        using var volume = new MountedMftFake(MftDumpFixture.Standard());

        Assert.AreEqual(FileNameLookupOutcome.Superseded, Read((99, 1)).Single().Outcome);
        Assert.IsEmpty(volume.Queried);
    }

    [TestMethod]
    [DataRow(true, ExtensionNameFixture.DirectoryName, DisplayName = "the lowest extension names the file")]
    [DataRow(false, "Second", DisplayName = "a free extension is passed over for the next")]
    public void Lookup_NameOnlyInExtensionRecords_FollowsThemThroughTheSameCall(bool lowestInUse, string expected)
    {
        var dump = ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            ListsExtensions = true,
            SecondExtensionRecordNumber = 28
        });
        if (!lowestInUse)
        {
            dump[(24 * MountedMftFake.RecordSize) + 0x16] = 0;
        }

        using var volume = new MountedMftFake(dump);

        var answer = Read((BaseRecord, BaseSequence)).Single();

        Assert.AreEqual(new FileNameResolution(BaseRecord, BaseSequence, FileNameLookupOutcome.Resolved, 5, expected), answer);
        Assert.AreSequenceEqual(lowestInUse ? [BaseRecord, 24L] : [BaseRecord, 24L, 28L], volume.Queried);
    }

    [TestMethod]
    public void Lookup_ExtensionRecordCallFails_IsUnreadable()
    {
        using var volume = new MountedMftFake(ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            ListsExtensions = true,
            SecondExtensionRecordNumber = 28
        }))
        {
            CorruptRecords = new HashSet<long> { 24 }
        };

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, Read((BaseRecord, BaseSequence)).Single().Outcome,
            "the lower extension may hold the name, so the next one is no answer");
    }

    [TestMethod]
    public void Lookup_NonresidentAttributeList_IsUnreadable()
    {
        var dump = ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            BaseOmitsStandardInformation = true,
            ListsExtensions = true
        });
        var record = dump.AsSpan(BaseRecord * MountedMftFake.RecordSize, MountedMftFake.RecordSize);
        var list = record[MftDumpFixture.FirstAttributeOffset(record)..];
        Assert.AreEqual(0x20u, BinaryPrimitives.ReadUInt32LittleEndian(list), "the list is the base's first attribute");
        const int formCodeOffset = 8;
        list[formCodeOffset] = 1;
        using var volume = new MountedMftFake(dump);

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, Read((BaseRecord, BaseSequence)).Single().Outcome);
    }

    /// <summary>
    ///     A record arrives with its sector ends restored. One whose restored ends happen to equal its update sequence
    ///     number looks unrestored, and restoring it again would put stale bytes over its name.
    /// </summary>
    [TestMethod]
    public void Lookup_SectorEndsMatchTheUpdateSequenceNumber_AreNotRestoredAgain()
    {
        // The name covers the end of the first sector, and every character's bytes equal the update sequence number.
        var name = new string('\u0101', 200);
        var dump = MftDumpFixture.Build(MountedMftFake.RecordSize, 16,
            new Dictionary<int, DumpRecord>(MftDumpFixture.StandardRecords()) { [7] = new(name, 6) { Size = null } });
        var record = dump.AsSpan(7 * MountedMftFake.RecordSize, MountedMftFake.RecordSize);
        Assert.AreEqual(0x0101, BinaryPrimitives.ReadUInt16LittleEndian(record[(MftDumpFixture.UpdateSequenceArrayOffset + 2)..]),
            "the first sector ends inside the name");
        using var volume = new MountedMftFake(dump);

        Assert.AreEqual(new FileNameResolution(7, 1, FileNameLookupOutcome.Resolved, 6, name), Read((7, 1)).Single());
    }

    [TestMethod]
    public void Lookup_OneRecordsCallFails_LeavesOnlyThatRecordUnreadable()
    {
        using var volume = new MountedMftFake(MftDumpFixture.Standard())
        {
            CorruptRecords = new HashSet<long> { 7 }
        };

        var answers = Read((6, 1), (7, 1), (8, 1));

        Assert.AreEqual("documents", answers[0].Name);
        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answers[1].Outcome);
        Assert.AreEqual("Deep", answers[2].Name);
    }

    [TestMethod]
    public void Lookup_AnswerIsNotOneWholeRecord_IsUnreadable()
    {
        using var volume = new MountedMftFake(MftDumpFixture.Standard()) { AnsweredRecordLength = 512 };

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, Read((7, 1)).Single().Outcome);
    }

    [TestMethod]
    [DataRow(5u, 1024u, 0, "Failed to query the NTFS volume data. Error: 5")]
    [DataRow(0u, 1000u, 0, "The NTFS volume reports an unsupported MFT record size: 1000")]
    [DataRow(0u, 1024u, 1, "Failed to allocate file record reader")]
    [DataRow(0u, 1024u, NativeTestHooks.InlineReaderException, "Out of memory in native operation")]
    public void OpenReader_VolumeCannotServeRecords_FailsWithTheReason(uint volumeDataError, uint recordSize,
        int allocationFault, string expected)
    {
        using var volume = new MountedMftFake(MftDumpFixture.Standard())
        {
            VolumeDataError = volumeDataError,
            ReportedRecordSize = recordSize
        };
        NativeTestHooks.NativeSetAllocFailCountdown(allocationFault);
        using var handle = FakeVolumeHandle.Create();

        var failure = Assert.ThrowsExactly<IOException>(() => NativeMftRecordReader.OpenMounted(handle));

        Assert.AreEqual(expected, failure.Message);
    }

    [TestMethod]
    public void OpenReader_WithoutAnInfoBlock_ReturnsNoReader() =>
        Assert.AreEqual(IntPtr.Zero, NativeTestHooks.NativeOpenMftFileRecordReaderRaw(IntPtr.Zero, IntPtr.Zero));

    [TestMethod]
    public void OpenReader_HandleIsNoVolume_ReportsTheSystemError()
    {
        using var closed = new Microsoft.Win32.SafeHandles.SafeFileHandle(IntPtr.Zero, false);

        var failure = Assert.ThrowsExactly<IOException>(() => NativeMftRecordReader.OpenMounted(closed));

        Assert.AreEqual("Failed to query the NTFS volume data. Error: 6", failure.Message);
    }

    static FileNameResolution[] Read(params (long Record, ushort Sequence)[] wanted)
    {
        using var handle = FakeVolumeHandle.Create();
        using var reader = NativeMftRecordReader.OpenMounted(handle);
        var answers = new FileNameResolution?[wanted.Length];
        reader.ReadFileNames(wanted.Select(file => new MftRecordReadRequest(file.Record, file.Sequence)).ToArray(),
            (requestIndex, outcome, content) =>
            {
                Assert.IsNull(answers[requestIndex], $"request {requestIndex} was answered twice");
                answers[requestIndex] = FileNameResolution.FromLookup((ulong)wanted[requestIndex].Record,
                    wanted[requestIndex].Sequence, outcome, content);
            }, CancellationToken.None);
        return [.. answers.Select(answer => answer ?? throw new AssertFailedException("a request was not answered"))];
    }
}
