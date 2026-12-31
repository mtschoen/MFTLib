namespace MFTLib.Tests.TestSupport;

/// <summary>
///     A directory whose name is in an extension record that refers back to the base. When present, the base's
///     <c>$ATTRIBUTE_LIST</c> has a placeholder payload with no list entries. The tree is the standard one plus
///     record <see cref="BaseRecordNumber" /> <c>Spilled</c> under the root and <see cref="ChildRecordNumber" />
///     <c>inside.txt</c> under it.
/// </summary>
static class ExtensionNameFixture
{
    internal const int BaseRecordNumber = 12;
    internal const int ChildRecordNumber = 13;
    internal const string DirectoryName = "Spilled";
    internal const ushort BaseSequenceNumber = 3;
    internal const int SecondBaseRecordNumber = 14;
    internal const int SecondBaseExtensionRecordNumber = 26;
    internal const string SecondBaseName = "Another";

    internal sealed record Options
    {
        /// <summary>Where the extension record that carries the name sits.</summary>
        internal int ExtensionRecordNumber { get; init; } = 24;

        /// <summary>The base keeps only the DOS 8.3 name, as a base keeps the short one of a pair it split.</summary>
        internal bool BaseKeepsDosName { get; init; }

        /// <summary>A Win32 name the base keeps in its own record beside the ones its extension records hold.</summary>
        internal string? BaseOwnName { get; init; }

        internal bool BaseHasAttributeList { get; init; } = true;

        /// <summary>The base sequence the extension's base reference carries.</summary>
        internal ushort ReferencedSequenceNumber { get; init; } = BaseSequenceNumber;

        internal bool ExtensionInUse { get; init; } = true;

        /// <summary>The namespace of the extension's name; 2 is DOS only.</summary>
        internal byte ExtensionNamespace { get; init; } = 1;

        /// <summary>A second extension, at this record, carries the name <c>Second</c>.</summary>
        internal int? SecondExtensionRecordNumber { get; init; }

        /// <summary>The directory the second extension's name is in.</summary>
        internal ulong SecondExtensionParent { get; init; } = 5;

        /// <summary>The namespace of the second extension's name; 2 is DOS only.</summary>
        internal byte SecondExtensionNamespace { get; init; } = 1;

        /// <summary>More names the first extension carries after its own.</summary>
        internal IReadOnlyList<(string Name, ulong Parent)> FurtherExtensionNames { get; init; } = [];

        /// <summary>The base's <c>$ATTRIBUTE_LIST</c> is nonresident, so its entries are not in the record.</summary>
        internal bool NonresidentList { get; init; }

        /// <summary>The raw value of the base's <c>$ATTRIBUTE_LIST</c>, replacing the entries the other options build.</summary>
        internal byte[]? RawAttributeList { get; init; }

        /// <summary>The base carries no <c>$STANDARD_INFORMATION</c>, so its row takes its attributes and time from the name.</summary>
        internal bool BaseOmitsStandardInformation { get; init; }

        /// <summary>
        ///     A second spilled base, <see cref="SecondBaseRecordNumber" />, is named <see cref="SecondBaseName" /> by an
        ///     extension record at <see cref="SecondBaseExtensionRecordNumber" />.
        /// </summary>
        internal bool SecondSpilledBase { get; init; }

        /// <summary>The base is a file with no data attribute of its own instead of a directory.</summary>
        internal bool File { get; init; }

        /// <summary>
        ///     The base's <c>$ATTRIBUTE_LIST</c> holds real entries, as NTFS writes them: a <c>$FILE_NAME</c> entry for
        ///     the base itself and one for each extension record, instead of the placeholder payload.
        /// </summary>
        internal bool ListsExtensions { get; init; }
    }

    /// <summary>The sequence number every extension record of the fixture carries.</summary>
    internal const ushort ExtensionSequenceNumber = 9;

    internal static byte[] Build(Options? options = null)
    {
        options ??= new Options();
        var records = MftDumpFixture.StandardRecords();
        records[BaseRecordNumber] = new DumpRecord(options.BaseOwnName ?? (options.BaseKeepsDosName ? "SPILLE~1" : DirectoryName), 5)
        {
            IsDirectory = !options.File,
            Size = null,
            SequenceNumber = BaseSequenceNumber,
            AttributeList = options.BaseHasAttributeList,
            AttributeListEntries = options.ListsExtensions ? ListEntries(options) : null,
            AttributeListBytes = options.RawAttributeList,
            AttributeListFormCode = options.NonresidentList ? (byte)1 : (byte)0,
            OmitFileName = !options.BaseKeepsDosName && options.BaseOwnName is null,
            OmitStandardInformation = options.BaseOmitsStandardInformation,
            FileNameNamespace = options.BaseOwnName is null ? (byte)2 : (byte)1
        };
        records[ChildRecordNumber] = new DumpRecord("inside.txt", BaseRecordNumber) { Size = 5 };
        records[options.ExtensionRecordNumber] = Extension(DirectoryName, options, options.ExtensionNamespace) with
        {
            FurtherNames = options.FurtherExtensionNames
        };
        if (options.SecondExtensionRecordNumber is { } second)
        {
            records[second] = Extension("Second", options, options.SecondExtensionNamespace) with
            {
                Parent = options.SecondExtensionParent
            };
        }

        if (options.SecondSpilledBase)
        {
            records[SecondBaseRecordNumber] = new DumpRecord(SecondBaseName, 5)
            {
                IsDirectory = true,
                Size = null,
                SequenceNumber = BaseSequenceNumber,
                AttributeList = true,
                OmitFileName = true,
                FileNameNamespace = 2
            };
            records[SecondBaseExtensionRecordNumber] = Extension(SecondBaseName, options, 1) with
            {
                BaseReference = ((ulong)BaseSequenceNumber << 48) | SecondBaseRecordNumber
            };
        }

        return MftDumpFixture.Build(1024, 32, records);
    }

    /// <summary>
    ///     One entry of an attribute list laid out as NTFS writes it, padded to 32 bytes; <paramref name="recordLength" />
    ///     is what the entry claims, not what it occupies.
    /// </summary>
    internal static byte[] ListEntry(uint typeCode, ushort recordLength, ulong segmentReference)
    {
        var entry = new byte[0x20];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(entry, typeCode);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(4), recordLength);
        entry[7] = 0x1A;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(0x10), segmentReference);
        return entry;
    }

    /// <summary>The file reference an attribute list entry or extension record carries for a record and its sequence.</summary>
    internal static ulong Reference(int record, ushort sequence) => ((ulong)sequence << 48) | (uint)record;

    static List<(uint TypeCode, ulong SegmentReference)> ListEntries(Options options)
    {
        const uint fileNameType = 0x30;
        List<(uint TypeCode, ulong SegmentReference)> entries =
        [
            (0x10, Reference(BaseRecordNumber, BaseSequenceNumber)),
            (fileNameType, Reference(BaseRecordNumber, BaseSequenceNumber)),
            (fileNameType, Reference(options.ExtensionRecordNumber, ExtensionSequenceNumber))
        ];
        if (options.SecondExtensionRecordNumber is { } second)
        {
            entries.Add((fileNameType, Reference(second, ExtensionSequenceNumber)));
        }

        return entries;
    }

    static DumpRecord Extension(string name, Options options, byte nameSpace) =>
        new(name, 5)
        {
            InUse = options.ExtensionInUse,
            Size = null,
            SequenceNumber = ExtensionSequenceNumber,
            OmitStandardInformation = true,
            FileNameNamespace = nameSpace,
            BaseReference = ((ulong)options.ReferencedSequenceNumber << 48) | BaseRecordNumber
        };
}
