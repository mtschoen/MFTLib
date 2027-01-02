using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

public sealed partial class MftFileLayoutTests
{
    const int FirstStream = 152;
    const int StreamHeaderBytes = 48;
    const int SecondStream = FirstStream + 72;

    [TestMethod]
    [DataRow("resident", 0x04 | 0x08, 0, 0L, 37L)]
    [DataRow("sparse", 0x08, 0x8000, 0L, 8192L)]
    [DataRow("compressed", 0, 0x0001, 4096L, 50001L)]
    [DataRow("empty", 0x04 | 0x08, 0, 0L, 0L)]
    [DataRow("fragmented", 0, 0, 1L << 36, (1L << 36) - 17)]
    public void Layout_ReportsLogicalSizeFromUnnamedData(string scenario, int flags, int attributes,
        long allocation, long length)
    {
        byte[] streams = [.. LayoutStream(0x80, "alternate", 123, followedByStream: true),
            .. LayoutStream(0x80, "", length, allocation, flags, attributes)];
        using var volume = new MountedMftFake(HardLinkVolume.Build(HardLinkVolume.Records()))
        {
            LayoutAnswer = SizeLayout(streams)
        };

        var result = Query();
        Assert.AreEqual(length, result.LogicalSize, scenario);
        Assert.AreEqual(1200L, result.Answer!.Value.LastUsn);
        Assert.AreEqual("file", result.Answer.Value.Names.Single().Name);
        Assert.AreEqual(65536u, volume.LinkQueries.Single().BufferBytes);
    }

    [TestMethod]
    [DataRow("named streams only")]
    [DataRow("no data stream")]
    [DataRow("no stream entries")]
    [DataRow("directory")]
    [DataRow("reused record")]
    public void Layout_WithoutMatchingUnnamedFileData_HasNoSize(string scenario)
    {
        var streams = scenario switch
        {
            "named streams only" => LayoutStream(0x80, "alternate", 123),
            "no data stream" => LayoutStream(0x10, "", 72),
            "no stream entries" => [],
            _ => LayoutStream(0x80, "", 91)
        };
        var reused = scenario == "reused record";
        var returned = reused ? (5UL << 48) | 9 : Reference;
        using var volume = new MountedMftFake(HardLinkVolume.Build(HardLinkVolume.Records()))
        {
            LayoutAnswer = SizeLayout(streams, returned, scenario == "directory")
        };

        var result = Query();
        Assert.IsNull(result.LogicalSize);
        if (reused)
        {
            Assert.AreEqual(FileLayoutMiss.ReusedRecord, result.Miss);
            Assert.AreEqual(returned, result.ReturnedReference);
            Assert.IsNull(result.Answer);
        }
        else
        {
            Assert.IsNotNull(result.Answer);
        }
    }

    [TestMethod]
    [DataRow(44, 0, -1, "stream header")]
    [DataRow(44, 0, 40, "overlaps a name")]
    [DataRow(44, 0, 72, "overlaps extra information")]
    [DataRow(FirstStream, FirstStream + StreamHeaderBytes - 1, 2, "stream header")]
    [DataRow(FirstStream + 44, 0, -2, "StreamIdentifierLength")]
    [DataRow(FirstStream + 44, 0, 3, "StreamIdentifierLength")]
    [DataRow(FirstStream + 4, 0, 48, "NextStreamOffset")]
    [DataRow(FirstStream + 4, 0, int.MaxValue, "NextStreamOffset")]
    [DataRow(SecondStream + 28, 0, -1, "EndOfFile")]
    [DataRow(FirstStream + 44, 0, 0, "duplicate unnamed")]
    [DataRow(SecondStream + 44, 0, 2, "truncated stream identifier")]
    public void Layout_MalformedStreams_IdentifyReferenceAndRule(int offset, int truncate, int value, string rule)
    {
        byte[] streams = [.. LayoutStream(0x80, "alternate!", 123, followedByStream: true), .. LayoutStream(0x80, "", 51)];
        var layout = SizeLayout(streams);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(offset), value);
        using var volume = new MountedMftFake(HardLinkVolume.Build(HardLinkVolume.Records()))
        {
            LayoutAnswer = truncate == 0 ? layout : layout[..truncate]
        };

        var failure = Assert.ThrowsExactly<InvalidDataException>(() => Query());
        Assert.Contains($"{Reference:X16}", failure.Message);
        Assert.Contains(rule, failure.Message);
    }

    [TestMethod]
    [TestCategory("RequiresAdmin")]
    public void LiveLayout_ReportsWindowsFileLengthsIncludingWhileGrowing()
    {
        if (!ElevationUtilities.DefaultProvider.IsElevated())
        {
            Assert.Inconclusive("Requires admin.");
        }
        using var directory = new TempDirectory("mftlib-layout-size");
        var root = HandleBoundFile.VolumePathOf(directory.Path);
        var drive = new DriveInfo(root);
        if (root.Length != 3 || drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
        {
            Assert.Inconclusive("Requires a temporary directory on a local NTFS drive.");
        }
        using var volume = MftVolume.Open(new VolumeKey(root[0]));
        var resident = Path.Combine(directory.Path, "resident");
        File.WriteAllBytes(resident, [1, 2, 3]);
        using var residentStream = File.OpenRead(resident);
        AssertWindowsLength(volume, residentStream);

        using var sparse = File.Create(Path.Combine(directory.Path, "sparse"));
        const uint setSparse = 0x000900C4;
        Assert.IsTrue(Kernel32.Hooks._deviceIoControl(sparse.SafeFileHandle, setSparse,
            IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero), $"FSCTL_SET_SPARSE: {Marshal.GetLastWin32Error()}");
        sparse.SetLength(64 * 1024);
        AssertWindowsLength(volume, sparse);

        using var empty = File.Create(Path.Combine(directory.Path, "empty"));
        AssertWindowsLength(volume, empty);

        using var growing = File.Create(Path.Combine(directory.Path, "growing"));
        growing.SetLength(4096);
        AssertWindowsLength(volume, growing);
        growing.SetLength(8193);
        AssertWindowsLength(volume, growing);
    }

    static void AssertWindowsLength(MftVolume volume, FileStream stream)
    {
        var handle = stream.SafeFileHandle;
        Assert.IsTrue(Kernel32.GetFileInformationByHandle(handle, out var info));
        var reference = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        var result = volume.QueryLinks(reference, CancellationToken.None);
        Assert.AreEqual(RandomAccess.GetLength(handle), result.LogicalSize, stream.Name);
    }

    static byte[] SizeLayout(byte[] streams, ulong returned = Reference, bool directory = false)
    {
        var layout = new byte[FirstStream + streams.Length];
        BinaryPrimitives.WriteInt32LittleEndian(layout, 1);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(4), 16);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(16), 1);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(28), directory ? (int)FileAttributes.Directory : 0);
        BinaryPrimitives.WriteUInt64LittleEndian(layout.AsSpan(32), returned);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(40), 40);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(44), streams.Length == 0 ? 0 : FirstStream - 16);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(48), 72);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(52), 64);
        BinaryPrimitives.WriteInt64LittleEndian(layout.AsSpan(64), 5);
        BinaryPrimitives.WriteInt32LittleEndian(layout.AsSpan(72), 8);
        Encoding.Unicode.GetBytes("file", layout.AsSpan(80));
        BinaryPrimitives.WriteInt64LittleEndian(layout.AsSpan(136), 1200);
        streams.CopyTo(layout, FirstStream);
        return layout;
    }

    static byte[] LayoutStream(int type, string identifier, long length, long allocation = 0, int flags = 0,
        int attributes = 0, bool followedByStream = false)
    {
        var identifierBytes = Encoding.Unicode.GetBytes(identifier);
        var entry = new byte[(StreamHeaderBytes + identifierBytes.Length + 7) & ~7];
        BinaryPrimitives.WriteInt32LittleEndian(entry, 2);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(4), followedByStream ? entry.Length : 0);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(8), flags);
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(16), allocation);
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(24), length);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(36), type);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(40), attributes);
        BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(44), identifierBytes.Length);
        identifierBytes.CopyTo(entry, StreamHeaderBytes);
        return entry;
    }
}
