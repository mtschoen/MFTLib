using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

/// <summary>
///     The native record reader's file name lookup, through a dump file so the same records exist on Windows and Linux.
///     It answers the name and parent a scan gives a file (the first non-DOS <c>$FILE_NAME</c> of the base record, or the
///     first in link order of the extension records the base's attribute list names), and never a stale answer for a record that
///     is free or carries another sequence number
///     (issue 1008).
/// </summary>
[TestClass]
[TestCategory("DumpFile")]
[DoNotParallelize]
public sealed class FileNameLookupNativeTests : IDisposable
{
    readonly TempDirectory _directory = new("mftlib-file-names");

    public void Dispose()
    {
        NativeTestHooks.NativeResetTestState();
        _directory.Dispose();
    }

    [TestMethod]
    [TestCategory("Smoke")]
    public void Lookup_BaseRecordWithItsOwnName_ReturnsTheNameAndParent()
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, MftDumpFixture.Standard());

        var answers = Read(path, (9, 1), (7, 1));

        Assert.AreEqual(new FileNameResolution(9, 1, FileNameLookupOutcome.Resolved, 8, "leaf.txt"), answers[0],
            "the wanted list starts unsorted, so each answer reaches its own position only through the permutation");
        Assert.AreEqual(new FileNameResolution(7, 1, FileNameLookupOutcome.Resolved, 6, "Notes.txt"), answers[1]);
    }

    [TestMethod]
    public void Lookup_RecordFreedReusedOrPastTheEnd_IsSuperseded()
    {
        var records = MftDumpFixture.StandardRecords();
        records[11] = new DumpRecord("freed.txt", 5) { InUse = false };
        var path = MftDumpFixture.WriteFile(_directory.Path, MftDumpFixture.Build(1024, 16, records));

        var answers = Read(path, (7, 2), (11, 1), (99, 1));

        Assert.IsTrue(answers.All(answer => answer.Outcome == FileNameLookupOutcome.Superseded),
            string.Join(", ", answers));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "base keeps only its DOS name")]
    [DataRow(false, DisplayName = "base keeps no name")]
    public void Lookup_NameOnlyInAnExtensionRecord_ReturnsTheExtensionsName(bool baseKeepsDosName)
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            BaseKeepsDosName = baseKeepsDosName,
            ListsExtensions = true
        }));

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(new FileNameResolution(ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber,
            FileNameLookupOutcome.Resolved, 5, ExtensionNameFixture.DirectoryName), answer);
    }

    [TestMethod]
    [DataRow(8, 5, "Second", DisplayName = "lower record, first name")]
    [DataRow(28, 5, "Second", DisplayName = "higher record, first name")]
    [DataRow(8, 6, ExtensionNameFixture.DirectoryName, DisplayName = "first name in a later directory")]
    public void Lookup_TwoExtensionRecordsWithNames_TakesTheOneTheScanTakes(int secondRecord, int secondParent,
        string expected)
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            SecondExtensionRecordNumber = secondRecord,
            SecondExtensionParent = (ulong)secondParent,
            ListsExtensions = true
        }));

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(expected, answer.Name);
        Assert.AreEqual(expected, DirectParse.ParseFile(path, out _, 8)
            .Single(row => row.RecordNumber == ExtensionNameFixture.BaseRecordNumber).FileName);
    }

    /// <summary>Only a mounted file system can say what a nonresident list holds now, and a dump has none.</summary>
    [TestMethod]
    public void Lookup_NonresidentAttributeListInADump_IsUnreadable()
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(
            new ExtensionNameFixture.Options { ListsExtensions = true, NonresidentList = true }));

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answer.Outcome);
    }

    /// <summary>An extension that does not refer back to this incarnation, and a list with no entries, name nothing.</summary>
    [TestMethod]
    [DataRow("sequence", DisplayName = "extension names an earlier base incarnation")]
    [DataRow("freed", DisplayName = "extension is free")]
    [DataRow("placeholder", DisplayName = "attribute list has no entries")]
    [DataRow("past-end", DisplayName = "extension slot is past the end of the dump")]
    public void Lookup_NoEligibleExtensionName_IsUnreadable(string scenario)
    {
        var options = scenario switch
        {
            "sequence" => new ExtensionNameFixture.Options { ReferencedSequenceNumber = 4, ListsExtensions = true },
            "freed" => new ExtensionNameFixture.Options { ExtensionInUse = false, ListsExtensions = true },
            "placeholder" => new ExtensionNameFixture.Options(),
            "past-end" => new ExtensionNameFixture.Options
            {
                RawAttributeList = ExtensionNameFixture.ListEntry(0x30, 0x20,
                    ExtensionNameFixture.Reference(32, ExtensionNameFixture.ExtensionSequenceNumber))
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(options));

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answer.Outcome);
    }

    [TestMethod]
    public void Lookup_ResidentAttributeListValueExtendsPastTheAttribute_IsUnreadable()
    {
        const int recordSize = 1024;
        var dump = ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            BaseOmitsStandardInformation = true,
            RawAttributeList = ExtensionNameFixture.ListEntry(0x30, 0x20,
                ExtensionNameFixture.Reference(24, ExtensionNameFixture.ExtensionSequenceNumber))
        });
        var record = dump.AsSpan(ExtensionNameFixture.BaseRecordNumber * recordSize, recordSize);
        var list = record[MftDumpFixture.FirstAttributeOffset(record)..];
        // The extension entry fits, but the declared value includes one byte of the following end marker.
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(list[0x10..], 0x21);
        var path = MftDumpFixture.WriteFile(_directory.Path, dump);

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answer.Outcome);
        Assert.AreEqual(string.Empty, answer.Name);
    }

    [TestMethod]
    [DataRow(2, DisplayName = "the first extension")]
    [DataRow(3, DisplayName = "an extension after one that already gave a name")]
    public void Lookup_ExtensionReadFails_IsUnreadable(int failingRead)
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(
            new ExtensionNameFixture.Options { SecondExtensionRecordNumber = 28, ListsExtensions = true }));
        NativeTestHooks.NativeSetReadFailCountdown(failingRead);

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answer.Outcome);
        Assert.AreEqual(string.Empty, answer.Name);
    }

    [TestMethod]
    public void Lookup_ExtensionWithTheFirstNameHasOnlyADosName_UsesTheOther()
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(
            new ExtensionNameFixture.Options
            {
                SecondExtensionNamespace = 2,
                SecondExtensionRecordNumber = 28,
                ListsExtensions = true
            }));

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(ExtensionNameFixture.DirectoryName, answer.Name);
        Assert.AreEqual(FileNameLookupOutcome.Resolved, answer.Outcome);
    }

    [TestMethod]
    public void Lookup_ExtensionRecordItself_IsUnreadable()
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            ListsExtensions = true
        }));

        var answer = Read(path, (24, ExtensionNameFixture.ExtensionSequenceNumber)).Single();

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answer.Outcome, "an extension record names no file of its own");
    }

    // The entries of a base's attribute list name the extension records that may hold its name; a list that cannot
    // be walked leaves the answer unreadable, because a preceding name cannot be ruled out.
    [TestMethod]
    [DataRow(8, DisplayName = "entry shorter than its header")]
    [DataRow(0x40, DisplayName = "entry running past the end of the list")]
    public void Lookup_AttributeListEntryThatCannotBeWalked_IsUnreadable(int claimedEntryLength)
    {
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            RawAttributeList = ExtensionNameFixture.ListEntry(0x30, (ushort)claimedEntryLength,
                ExtensionNameFixture.Reference(24, ExtensionNameFixture.ExtensionSequenceNumber))
        }));

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answer.Outcome);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "after a named extension")]
    [DataRow(false, DisplayName = "before any entry")]
    public void Lookup_AttributeListWithAZeroLengthEntry_EndsTheListThere(bool nameFirst)
    {
        var extension = ExtensionNameFixture.ListEntry(0x30, 0x20,
            ExtensionNameFixture.Reference(24, ExtensionNameFixture.ExtensionSequenceNumber));
        var terminator = ExtensionNameFixture.ListEntry(0x30, 0, 0);
        var path = MftDumpFixture.WriteFile(_directory.Path, ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            RawAttributeList = nameFirst ? [.. extension, .. terminator, .. extension] : [.. terminator, .. extension]
        }));

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(nameFirst ? FileNameLookupOutcome.Resolved : FileNameLookupOutcome.Unreadable, answer.Outcome);
        Assert.AreEqual(nameFirst ? ExtensionNameFixture.DirectoryName : string.Empty, answer.Name);
    }

    // The extension record with the first name cannot name the base, so the lookup takes the other, as the scan does.
    [TestMethod]
    [DataRow("signature", DisplayName = "extension without the FILE signature")]
    [DataRow("fixup", DisplayName = "extension with a bad fixup")]
    [DataRow("base", DisplayName = "extension of another base")]
    public void Lookup_ExtensionRecordThatCannotNameTheBase_IsPassedOverForTheOther(string scenario)
    {
        var dump = ExtensionNameFixture.Build(new ExtensionNameFixture.Options
        {
            SecondExtensionRecordNumber = 28,
            ListsExtensions = true
        });
        var first = dump.AsSpan(28 * 1024, 1024);
        switch (scenario)
        {
            case "signature":
                first[..4].Clear();
                break;
            case "fixup":
                first[510] ^= 0xFF;
                break;
            case "base":
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(first[0x20..],
                    ExtensionNameFixture.Reference(ExtensionNameFixture.ChildRecordNumber, ExtensionNameFixture.BaseSequenceNumber));
                break;
        }

        var path = MftDumpFixture.WriteFile(_directory.Path, dump);

        var answer = Read(path, (ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber)).Single();

        Assert.AreEqual(new FileNameResolution(ExtensionNameFixture.BaseRecordNumber, ExtensionNameFixture.BaseSequenceNumber,
            FileNameLookupOutcome.Resolved, 5, ExtensionNameFixture.DirectoryName), answer);
    }

    [TestMethod]
    public void Lookup_BaseWhoseOwnNameAttributeRunsPastItsEnd_IsUnreadable()
    {
        var dump = MftDumpFixture.Standard();
        var record = dump.AsSpan(7 * 1024, 1024);
        const int standardInformationLength = 0x18 + 48;
        var nameLengthOffset = MftDumpFixture.FirstAttributeOffset(record) + standardInformationLength + 0x18 + 64;
        record[nameLengthOffset] = 200;
        var path = MftDumpFixture.WriteFile(_directory.Path, dump);

        var answers = Read(path, (7, 1), (9, 1));

        Assert.AreEqual(FileNameLookupOutcome.Unreadable, answers[0].Outcome, "a name that does not fit its attribute");
        Assert.AreEqual(FileNameLookupOutcome.Resolved, answers[1].Outcome, "its neighbour is answered");
    }

    static FileNameResolution[] Read(string dumpPath, params (long Record, ushort Sequence)[] wanted)
    {
        // The reader needs ascending records and answers by index into the sorted requests; the permutation maps that
        // index back to the position in wanted, for both the file's identity and the answer's place.
        var sortedPositions = Enumerable.Range(0, wanted.Length).OrderBy(position => wanted[position].Record).ToArray();
        var requests = sortedPositions
            .Select(position => new MftRecordReadRequest(wanted[position].Record, wanted[position].Sequence)).ToArray();
        var answers = new FileNameResolution?[wanted.Length];
        using var input = MftDumpInput.Open(dumpPath);
        using var reader = input.OpenMftRecordReader();
        reader.ReadFileNames(requests, (requestIndex, outcome, content) =>
        {
            var position = sortedPositions[requestIndex];
            Assert.IsNull(answers[position], $"position {position} was answered twice");
            answers[position] = FileNameResolution.FromLookup((ulong)wanted[position].Record, wanted[position].Sequence,
                outcome, content);
        }, CancellationToken.None);
        return [.. answers.Select(answer => answer ?? throw new AssertFailedException("a position was not answered"))];
    }
}
