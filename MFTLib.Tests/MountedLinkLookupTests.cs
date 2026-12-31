using System.Buffers.Binary;
using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The file name lookup of a watch for a file whose base record holds no name and whose attribute list is
///     nonresident: NTFS is asked for the file's links (<c>FSCTL_QUERY_FILE_LAYOUT</c>), and the answer is the link a
///     scan of the same records names the file by.
/// </summary>
[TestClass]
[DoNotParallelize]
[OSCondition(OperatingSystems.Windows)]
[TestCategory("OsSpecific")]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class MountedLinkLookupTests : IDisposable
{
    const int BaseRecord = ExtensionNameFixture.BaseRecordNumber;
    const ushort BaseSequence = ExtensionNameFixture.BaseSequenceNumber;
    const ulong BaseReference = ((ulong)BaseSequence << 48) | BaseRecord;
    const uint FirstBufferBytes = 64 * 1024;

    // Where the answer's first name entry starts: after the 16-byte header and the 40-byte file entry.
    const int FirstName = 56;

    readonly TempDirectory _directory = new("mftlib-link-lookup");

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        _directory.Dispose();
    }

    [TestMethod]
    [DataRow("one", 5, "Spilled", DisplayName = "one link")]
    [DataRow("lower-record-later-name", 5, "Second", DisplayName = "the first name is in the higher extension record")]
    [DataRow("later-directory", 5, "Spilled", DisplayName = "the lowest directory wins over the lowest name")]
    [DataRow("one-record", 5, "Spill", DisplayName = "several names in one extension record")]
    [DataRow("dos-only", 5, "Spilled", DisplayName = "a DOS-only name never names the file")]
    [DataRow("base-dos", 5, "Spilled", DisplayName = "the base keeps its DOS-only name")]
    public void Lookup_NonresidentListAndNamelessBase_ResolvesToTheNameAndParentTheScanPicks(string scenario,
        int expectedParent, string expectedName)
    {
        var options = Nonresident();
        var dump = ExtensionNameFixture.Build(scenario switch
        {
            "one" => options,
            "lower-record-later-name" => options with { SecondExtensionRecordNumber = 28 },
            "later-directory" => options with { SecondExtensionRecordNumber = 20, SecondExtensionParent = 6 },
            "one-record" => options with { FurtherExtensionNames = [("Spilled later", 5), ("Spill", 5), ("Another", 6)] },
            "dos-only" => options with { SecondExtensionRecordNumber = 20, SecondExtensionNamespace = 2 },
            "base-dos" => options with { BaseKeepsDosName = true },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        });
        using var volume = new MountedMftFake(dump);

        var answer = Lookup();

        Assert.AreEqual(Resolved((ulong)expectedParent, expectedName), answer);
        var scanned = DirectParse.ParseFile(MftDumpFixture.WriteFile(_directory.Path, dump), out _, 8)
            .Single(row => row.RecordNumber == BaseRecord);
        Assert.AreEqual(scanned.FileName, answer.Name);
        Assert.AreEqual(scanned.ParentRecordNumber, answer.ParentRecordNumber);
        Assert.AreSequenceEqual([(BaseReference, FirstBufferBytes)], volume.LinkQueries);
        Assert.AreSequenceEqual([BaseRecord], volume.Queried, "no extension record is read");
    }

    /// <summary>NTFS puts a new link's name in the base record when it has room, also with a nonresident list.</summary>
    [TestMethod]
    public void Lookup_NonresidentListAndABaseWithItsOwnName_KeepsTheBasesNameAsTheScanDoesWithoutALinkQuery()
    {
        var dump = ExtensionNameFixture.Build(Nonresident() with { BaseOwnName = "Zulu", SecondExtensionRecordNumber = 20 });
        using var volume = new MountedMftFake(dump);

        Assert.AreEqual(Resolved(5, "Zulu"), Lookup());

        Assert.AreEqual("Zulu", DirectParse.ParseFile(MftDumpFixture.WriteFile(_directory.Path, dump), out _, 8)
            .Single(row => row.RecordNumber == BaseRecord).FileName);
        Assert.IsEmpty(volume.LinkQueries);
    }

    [TestMethod]
    public void Lookup_LinksChangeAfterTheBaseRecordWasRead_AnswersWithTheLinksNtfsHasNow()
    {
        using var volume = new MountedMftFake(ExtensionNameFixture.Build(Nonresident() with { SecondExtensionRecordNumber = 28 }))
        {
            BeforeLinkQuery = fake => fake.Records = ExtensionNameFixture.Build(Nonresident())
        };

        Assert.AreEqual(Resolved(5, ExtensionNameFixture.DirectoryName), Lookup());
    }

    [TestMethod]
    [DataRow(true, DisplayName = "the file is deleted")]
    [DataRow(false, DisplayName = "the record is another file's")]
    public void Lookup_FileGoneByTheTimeItsLinksAreAsked_IsSuperseded(bool deleted)
    {
        using var volume = new MountedMftFake(ExtensionNameFixture.Build(Nonresident()))
        {
            BeforeLinkQuery = fake =>
            {
                var header = fake.Records.AsSpan(BaseRecord * MountedMftFake.RecordSize);
                BinaryPrimitives.WriteUInt16LittleEndian(header[0x10..], BaseSequence + 1);
                header[0x16] = deleted ? (byte)0 : (byte)1;
            }
        };

        Assert.AreEqual(FileNameLookupOutcome.Superseded, Lookup().Outcome);
    }

    [TestMethod]
    [DataRow(5u, false, DisplayName = "access denied")]
    [DataRow(1u, false, DisplayName = "the file system does not know the call")]
    [DataRow(38u, false, DisplayName = "no entry for a file whose record is still there")]
    [DataRow(38u, true, DisplayName = "no entry, and the record cannot be read again")]
    public void Lookup_LinkQueryFails_IsUnreadable(uint error, bool recordFailsAfterwards)
    {
        var corrupt = new HashSet<long>();
        using var volume = new MountedMftFake(ExtensionNameFixture.Build(Nonresident()))
        {
            LinkQueryError = error,
            CorruptRecords = corrupt,
            BeforeLinkQuery = _ =>
            {
                if (recordFailsAfterwards)
                {
                    corrupt.Add(BaseRecord);
                }
            }
        };

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, Lookup().Outcome);
        Assert.HasCount(1, volume.LinkQueries);
    }

    [TestMethod]
    [DataRow(200_000u, 3, true, DisplayName = "answered once the buffer is large enough")]
    [DataRow(uint.MaxValue, 5, false, DisplayName = "never answered: the buffer stops at 1 MiB")]
    public void Lookup_LinksDoNotFitTheBuffer_AsksAgainWithTwiceTheSize(uint bytesNeeded, int expectedQueries,
        bool resolves)
    {
        using var volume = new MountedMftFake(ExtensionNameFixture.Build(Nonresident()))
        {
            LinkBufferBytesNeeded = bytesNeeded
        };

        Assert.AreEqual(resolves ? FileNameLookupOutcome.Resolved : FileNameLookupOutcome.Unreadable, Lookup().Outcome);

        Assert.AreSequenceEqual(Enumerable.Range(0, expectedQueries).Select(step => FirstBufferBytes << step).ToArray(),
            volume.LinkQueries.Select(query => query.BufferBytes).ToArray());
    }

    [TestMethod]
    [DataRow("header", DisplayName = "shorter than its header")]
    [DataRow("file", DisplayName = "file entry past the end")]
    [DataRow("name", DisplayName = "name entry past the end")]
    [DataRow("name-text", DisplayName = "name text past the end")]
    [DataRow("odd-length", DisplayName = "name of half a character")]
    [DataRow("long-name", DisplayName = "name longer than NTFS allows")]
    [DataRow("next-name", DisplayName = "next name entry past the end")]
    public void Lookup_LinkAnswerIsMalformed_IsUnreadable(string scenario)
    {
        const int nameLength = FirstName + 16;
        using var volume = new MountedMftFake(ExtensionNameFixture.Build(Nonresident()))
        {
            CorruptLinkAnswer = answer =>
            {
                switch (scenario)
                {
                    case "header":
                        return 8;
                    case "file":
                        BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(4), answer.Length - 8);
                        break;
                    case "name":
                        return FirstName + 8;
                    case "name-text":
                        return FirstName + 26;
                    case "odd-length":
                        BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(nameLength), 13);
                        break;
                    case "long-name":
                        BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(nameLength), 512);
                        return (int)FirstBufferBytes;
                    case "next-name":
                        BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(FirstName), answer.Length);
                        break;
                }

                return answer.Length;
            }
        };

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, Lookup().Outcome);
    }

    [TestMethod]
    public void Lookup_FileHasNoLinkButItsDosName_IsUnreadable()
    {
        using var volume = new MountedMftFake(ExtensionNameFixture.Build(Nonresident() with { ExtensionNamespace = 2 }));

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, Lookup().Outcome);
    }

    static ExtensionNameFixture.Options Nonresident() => new() { ListsExtensions = true, NonresidentList = true };

    static FileNameResolution Resolved(ulong parent, string name) =>
        new(BaseRecord, BaseSequence, FileNameLookupOutcome.Resolved, parent, name);

    static FileNameResolution Lookup()
    {
        using var handle = FakeVolumeHandle.Create();
        using var reader = NativeMftRecordReader.OpenMounted(handle);
        FileNameResolution? answer = null;
        reader.ReadFileNames([new MftRecordReadRequest(BaseRecord, BaseSequence)], (_, outcome, content) =>
        {
            Assert.IsNull(answer, "the request was answered twice");
            answer = FileNameResolution.FromLookup(BaseRecord, BaseSequence, outcome, content);
        }, CancellationToken.None);
        return answer ?? throw new AssertFailedException("the request was not answered");
    }
}
