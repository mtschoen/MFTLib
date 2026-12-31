namespace MFTLib.Tests.TestSupport;

/// <summary>One name of one file, as a scan reports it: the file, the directory and the name.</summary>
readonly record struct FileName(ulong RecordNumber, ushort SequenceNumber, ulong Parent, string Name)
{
    public override string ToString() => $"{RecordNumber}:{SequenceNumber} under {Parent}: {Name}";
}

/// <summary>
///     A synthetic volume with every shape of hard link a scan meets, and an enumeration of its names that reads the
///     records a test declared rather than the bytes the parser reads.
/// </summary>
static class HardLinkVolume
{
    internal const int RecordCount = 64;

    const int One = 6;
    const int Two = 7;

    /// <summary>The record size read from extension records, applied to <c>kept.txt</c>.</summary>
    internal const int ExtensionDataSize = 99;

    internal static Dictionary<int, DumpRecord> Records()
    {
        var records = new Dictionary<int, DumpRecord>
        {
            [0] = new DumpRecord("$MFT", 5),
            [5] = new DumpRecord(".", 5) { IsDirectory = true },
            [One] = new DumpRecord("one", 5) { IsDirectory = true },
            [Two] = new DumpRecord("two", 5) { IsDirectory = true },
            [8] = new DumpRecord("plain.txt", 5) { Size = 3 },
            [9] = new DumpRecord("a.txt", One)
            {
                Size = 4,
                FurtherNames = [("b.txt", One), ("a.txt", Two), ("caf\u00e9.txt", 5)],
                ShortName = "A~1.TXT"
            },
            [10] = new DumpRecord("both.txt", 5) { FileNameNamespace = 3 },
            [11] = new DumpRecord("posix", 5) { FileNameNamespace = 0, FurtherNames = [("Posix", One)] },
            [12] = Spilled(3) with { IsDirectory = true },
            [13] = new DumpRecord("inside.txt", 12),
            [14] = new DumpRecord("kept.txt", One)
            {
                Size = null,
                SequenceNumber = 4,
                AttributeList = true,
                FurtherNames = [("second.txt", Two)]
            },
            [15] = new DumpRecord("dup.txt", One) { FurtherNames = [("dup.txt", One), ("other.txt", One), ("other.txt", One)] },
            [16] = new DumpRecord("freed.txt", One) { InUse = false, FurtherNames = [("freed-too.txt", Two)] },
            // Nameless and without an attribute list: no row, so none of its extension names is kept either.
            [17] = Spilled(1) with { AttributeList = false },
            [20] = Extension(12, 3, ("zeta", Two), ("alpha", Two)),
            [21] = Extension(12, 3, ("beta", One), ("alpha", Two)),
            [22] = Extension(14, 4, ("third.txt", 5), ("kept.txt", One)) with { Size = ExtensionDataSize },
            [23] = Extension(14, 9, ("stale.txt", 5)),
            [24] = Extension(14, 4, ("KEPT~1.TXT", 5)) with { FileNameNamespace = 2 },
            [25] = Extension(14, 4, ("freed-extension", 5)) with { InUse = false },
            [26] = Extension(30, 1, ("orphan", 5)),
            [27] = Extension(17, 1, ("unlisted", 5))
        };
        return records;
    }

    /// <summary>The dump bytes of <paramref name="records" />.</summary>
    internal static byte[] Build(IReadOnlyDictionary<int, DumpRecord> records, int recordCount = RecordCount) =>
        MftDumpFixture.Build(1024, recordCount, records);

    /// <summary>
    ///     Every distinct non-DOS name of every file with a row, record 0 apart (a volume image replaces it). A file
    ///     is an in-use base record with a name of its own, or an attribute list and a name in an extension.
    /// </summary>
    internal static FileName[] Names(IReadOnlyDictionary<int, DumpRecord> records)
    {
        var names = new HashSet<FileName>();
        foreach (var (number, record) in records)
        {
            if (number == 0 || record.BaseReference != 0 || !record.InUse)
            {
                continue;
            }

            var own = NamesOf(record).ToArray();
            if (own.Length == 0 && !record.AttributeList)
            {
                continue;
            }

            var extensions = records.Values.Where(extension => extension.InUse &&
                                                               extension.BaseReference ==
                                                               Reference(number, record.SequenceNumber));
            foreach (var (name, parent) in own.Concat(extensions.SelectMany(NamesOf)))
            {
                names.Add(new FileName((ulong)number, record.SequenceNumber, parent, name));
            }
        }

        return Sorted(names);
    }

    internal static FileName[] Sorted(IEnumerable<FileName> names) =>
    [
        .. names.OrderBy(name => name.RecordNumber).ThenBy(name => name.SequenceNumber).ThenBy(name => name.Parent)
            .ThenBy(name => name.Name, StringComparer.Ordinal)
    ];

    /// <summary>A base whose names all live in extension records.</summary>
    internal static DumpRecord Spilled(ushort sequenceNumber) => new("", 5)
    {
        Size = null,
        SequenceNumber = sequenceNumber,
        AttributeList = true,
        OmitFileName = true
    };

    /// <summary>An extension record of a base, carrying <paramref name="names" />.</summary>
    internal static DumpRecord Extension(int baseRecord, ushort baseSequence, params (string Name, ulong Parent)[] names) =>
        new(names[0].Name, names[0].Parent)
        {
            Size = null,
            OmitStandardInformation = true,
            BaseReference = Reference(baseRecord, baseSequence),
            FurtherNames = names[1..]
        };

    static ulong Reference(int record, ushort sequence) => ((ulong)sequence << 48) | (uint)record;

    static IEnumerable<(string Name, ulong Parent)> NamesOf(DumpRecord record)
    {
        if (record.FileNameNamespace == 2)
        {
            return [];
        }

        return record.OmitFileName ? record.FurtherNames : record.FurtherNames.Prepend((record.Name, record.Parent));
    }
}
