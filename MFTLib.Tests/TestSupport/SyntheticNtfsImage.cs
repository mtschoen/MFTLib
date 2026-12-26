namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Builds files the volume parser (ParseMftRecordsWithProgress) accepts in place of a volume
///     handle: an NTFS boot sector at offset 0 and an MFT starting at cluster 1 (offset 4096), with
///     512-byte sectors and 4096-byte clusters. The boot sector declares 1024-byte records, which the
///     parser reads off Windows and from an in-memory volume (NativeTestHooks.OpenMemoryVolume); on Windows
///     the record size of a file comes from the volume holding it, so a test that depends on it forces 1024
///     through SetVolumeRecordSizeOverride.
/// </summary>
static class SyntheticNtfsImage
{
    /// <summary>The file reference of the <c>$MFT</c> record WriteFileRecord writes: record 0, sequence number 1.</summary>
    internal const ulong MftReference = 1UL << 48;

    const int ClusterSize = 4096;
    const int RecordSize = 1024;

    /// <summary>
    ///     Writes <see cref="Build(int)" /> of <paramref name="recordCount" /> records to <paramref name="path" />.
    /// </summary>
    public static void Write(string path, int recordCount)
    {
        File.WriteAllBytes(path, Build(recordCount));
    }

    /// <summary>Writes <see cref="Build(byte[])" /> of <paramref name="mft" /> to <paramref name="path" />.</summary>
    public static void Write(string path, byte[] mft)
    {
        File.WriteAllBytes(path, Build(mft));
    }

    /// <summary>
    ///     An image whose MFT is <paramref name="recordCount" /> synthetic records (named
    ///     files under a root, so paths resolve), with record 0 replaced by an $MFT record whose
    ///     $DATA run covers them all. <paramref name="recordCount" /> must be a multiple of 4.
    /// </summary>
    public static byte[] Build(int recordCount)
    {
        using var temporaryFile = new TempFile(create: false);
        MftVolume.GenerateSyntheticMFT(temporaryFile.Path, (ulong)recordCount, 256);
        return Build(File.ReadAllBytes(temporaryFile.Path));
    }

    /// <summary>
    ///     An image whose MFT is the 1024-byte records of <paramref name="mft" />, with record 0
    ///     replaced by an $MFT record whose $DATA run covers them all. The MFT must be a whole number
    ///     of 4096-byte clusters.
    /// </summary>
    public static byte[] Build(byte[] mft)
    {
        var data = BuildBootSector(ClusterSize + mft.Length);
        mft.CopyTo(data, ClusterSize);
        Array.Clear(data, ClusterSize, RecordSize);
        WriteFileRecord(data, ClusterSize);
        var dataAttributeLength = WriteNonResidentDataAttribute(
            data, ClusterSize + 0x38, mft.Length, 1, mft.Length / ClusterSize);
        WriteEndMarker(data, ClusterSize + 0x38 + dataAttributeLength);
        return data;
    }

    public static byte[] BuildBootSector(int fileSize = 2 * 1024 * 1024)
    {
        var data = new byte[fileSize];
        data[3] = (byte)'N';
        data[4] = (byte)'T';
        data[5] = (byte)'F';
        data[6] = (byte)'S';
        data[0x0B] = 0x00;
        data[0x0C] = 0x02; // bytesPerSector = 512
        data[0x0D] = 0x08; // sectorsPerCluster = 8 (4096 bytes/cluster)
        data[0x30] = 0x01; // mftStart = cluster 1 (offset 4096)
        data[0x40] = 0xF6; // clustersPerFileRecord = -10: 2^10 = 1024-byte records
        return data;
    }

    /// <summary>
    ///     An in-use record with sequence number 1 and no attributes; a nonzero <paramref name="baseReference" /> makes
    ///     it an extension record.
    /// </summary>
    public static void WriteFileRecord(byte[] data, int offset, ushort usn = 0x0001, uint recordSize = RecordSize,
        ulong baseReference = 0)
    {
        data[offset] = 0x46;
        data[offset + 1] = 0x49;
        data[offset + 2] = 0x4C;
        data[offset + 3] = 0x45;
        var usaSize = (ushort)((recordSize / 512) + 1);
        data[offset + 4] = 0x30;
        data[offset + 5] = 0x00;
        data[offset + 6] = (byte)(usaSize & 0xFF);
        data[offset + 7] = (byte)(usaSize >> 8);
        var firstAttrOffset = (ushort)((48 + (usaSize * 2) + 7) & ~7);
        data[offset + 0x14] = (byte)(firstAttrOffset & 0xFF);
        data[offset + 0x15] = (byte)(firstAttrOffset >> 8);
        data[offset + 0x10] = 0x01; // sequence number
        data[offset + 0x16] = 0x01;
        BitConverter.GetBytes(baseReference).CopyTo(data, offset + 0x20);
        BitConverter.GetBytes(recordSize).CopyTo(data, offset + 0x1C);
        data[offset + 48] = (byte)(usn & 0xFF);
        data[offset + 49] = (byte)(usn >> 8);
        var sectorCount = (int)(recordSize / 512);
        for (var i = 0; i < sectorCount; i++)
        {
            data[offset + 50 + (i * 2)] = 0x00;
            data[offset + 51 + (i * 2)] = 0x00;
            var sectorEnd = ((i + 1) * 512) - 2;
            data[offset + sectorEnd] = (byte)(usn & 0xFF);
            data[offset + sectorEnd + 1] = (byte)(usn >> 8);
        }
    }

    public static int WriteNonResidentDataAttribute(byte[] data, int offset, long fileSize, int clusterOffset,
        int clusterCount)
    {
        data[offset] = 0x80; // TypeCode = Data
        data[offset + 4] = 0x48; // RecordLength = 72
        data[offset + 8] = 0x01; // FormCode = non-resident
        BitConverter.GetBytes(clusterCount - 1L).CopyTo(data, offset + 0x18); // HighestVcn
        data[offset + 0x20] = 0x40; // MappingPairsOffset
        var sizeBytes = BitConverter.GetBytes(fileSize);
        Array.Copy(sizeBytes, 0, data, offset + 0x28, 8);
        Array.Copy(sizeBytes, 0, data, offset + 0x30, 8);
        Array.Copy(sizeBytes, 0, data, offset + 0x38, 8);
        data[offset + 0x40] = 0x12;
        data[offset + 0x41] = (byte)(clusterCount & 0xFF);
        data[offset + 0x42] = (byte)((clusterCount >> 8) & 0xFF);
        data[offset + 0x43] = (byte)(clusterOffset & 0xFF);
        data[offset + 0x44] = 0x00;
        return 0x48;
    }

    /// <summary>
    ///     A later extent of the unnamed <c>$DATA</c>, whose first cluster is <paramref name="lowestVcn" /> of the
    ///     stream. As NTFS writes it, only the extent at zero carries the stream's sizes.
    /// </summary>
    public static int WriteDataExtent(byte[] data, int offset, long lowestVcn, int clusterOffset, int clusterCount)
    {
        var length = WriteNonResidentDataAttribute(data, offset, 0, clusterOffset, clusterCount);
        BitConverter.GetBytes(lowestVcn).CopyTo(data, offset + 0x10);
        BitConverter.GetBytes(lowestVcn + clusterCount - 1).CopyTo(data, offset + 0x18);
        return length;
    }

    /// <summary>An extension record of the <c>$MFT</c> holding one extent of its <c>$DATA</c>.</summary>
    public static void WriteMftExtensionRecord(byte[] data, int offset, ushort usn, long lowestVcn, int clusterOffset,
        int clusterCount)
    {
        WriteFileRecord(data, offset, usn, baseReference: MftReference);
        var attribute = offset + 0x38;
        WriteEndMarker(data, attribute + WriteDataExtent(data, attribute, lowestVcn, clusterOffset, clusterCount));
    }

    public static void WriteEndMarker(byte[] data, int offset)
    {
        data[offset] = 0xFF;
        data[offset + 1] = 0xFF;
        data[offset + 2] = 0xFF;
        data[offset + 3] = 0xFF;
    }
}
