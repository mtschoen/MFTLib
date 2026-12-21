using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MFTLib.NativeInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

// MftResult and MftRecord over mocked native results: disposal, batching, and the zero-length root name.
public partial class MockVolumeTests
{
    [TestMethod]
    public void MftResult_Dispose_TotalsRemainReadable()
    {
        MFTLibNative.Hooks._freeMftResult = FreeBuiltResult;
        var stream = new MftResult(BuildResult(3));
        stream.Dispose();

        Assert.AreEqual(3UL, stream.TotalRecords);
        Assert.AreEqual(3UL, stream.UsedRecords);
    }

    // --- MftResult Error and Dispose ---

    [TestMethod]
    public void MftResult_ErrorMessage_ThrowsInvalidOperation()
    {
        var errorResultPtr = BuildResult(0, errorMessage: "Volume read failed");
        MFTLibNative.Hooks._freeMftResult = Marshal.FreeHGlobal;

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
            new MftResult(errorResultPtr));

        Assert.AreEqual("Volume read failed", ex.Message);
    }

    [TestMethod]
    public void MftResult_Dispose_FreesNativeResult()
    {
        var freed = false;
        var resultPtr = BuildResult(1);
        MFTLibNative.Hooks._freeMftResult = ptr =>
        {
            var p = Marshal.PtrToStructure<MftParseResult>(ptr);
            if (p.Entries != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(p.Entries);
            }

            if (p.EntryStrings != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(p.EntryStrings);
            }

            Marshal.FreeHGlobal(ptr);
            freed = true;
        };

        var result = new MftResult(resultPtr);
        result.Dispose();

        Assert.IsTrue(freed);
    }

    [TestMethod]
    public void MftResult_Dispose_CalledTwice_FreesOnlyOnce()
    {
        var freeCount = 0;
        var resultPtr = BuildResult(1);
        MFTLibNative.Hooks._freeMftResult = ptr =>
        {
            var p = Marshal.PtrToStructure<MftParseResult>(ptr);
            if (p.Entries != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(p.Entries);
            }

            if (p.EntryStrings != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(p.EntryStrings);
            }

            Marshal.FreeHGlobal(ptr);
            freeCount++;
        };

        var result = new MftResult(resultPtr);
        result.Dispose();
        result.Dispose();

        Assert.AreEqual(1, freeCount);
    }

    [TestMethod]
    [DataRow(0u, false, DisplayName = "#700-deferred-empty-result")]
    [DataRow(0u, true, DisplayName = "#700-repeated-empty-result")]
    [DataRow(1u, false, DisplayName = "#700-deferred-nonempty-result")]
    [DataRow(1u, true, DisplayName = "#700-repeated-nonempty-result")]
    public void MftResult_EnumerationAfterDispose_ThrowsObjectDisposed(uint usedRecords, bool repeatEnumeration)
    {
        var resultPtr = BuildResult(usedRecords);
        MFTLibNative.Hooks._freeMftResult = _ => { };
        try
        {
            var result = new MftResult(resultPtr);
            PrepareBatches(result, repeatEnumeration, out var batches);
            result.Dispose();

            using var enumerator = batches.GetEnumerator();
            Assert.ThrowsExactly<ObjectDisposedException>(() => enumerator.MoveNext());
        }
        finally
        {
            FreeBuiltResult(resultPtr);
        }
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(-50)]
    [DataRow(-100)]
    public void MftResult_ReadBatches_ZeroOrNegativeBatchSize_ThrowsArgumentOutOfRangeException(int batchSize)
    {
        MFTLibNative.Hooks._freeMftResult = FreeBuiltResult;
        using var result = new MftResult(BuildResult(5));

        // Not enumerated: the batch size is rejected at the call.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => result.ReadBatches(batchSize));
    }

    [TestMethod]
    public void MftResult_ReadBatches_Disposed_ThrowsObjectDisposedException()
    {
        MFTLibNative.Hooks._freeMftResult = FreeBuiltResult;
        var result = new MftResult(BuildResult(5));
        result.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            result.ReadBatches(4096).ToList());
    }

    [TestMethod]
    public void MftResult_ReadBatches_BatchesMatchRecordsInOrder()
    {
        MFTLibNative.Hooks._freeMftResult = FreeBuiltResult;
        using var result = new MftResult(BuildResult(7));

        var batches = result.ReadBatches(3).ToList();

        Assert.HasCount(3, batches);
        Assert.HasCount(3, batches[0]);
        Assert.HasCount(3, batches[1]);
        Assert.HasCount(1, batches[2]);

        var concatenated = batches.SelectMany(b => b).ToArray();
        Assert.HasCount(7, concatenated);
        for (var i = 0; i < 7; i++)
        {
            Assert.AreEqual((ulong)i, concatenated[i].RecordNumber);
            Assert.AreEqual($"file{i}.txt", concatenated[i].FileName);
        }
    }

    [TestMethod]
    public void MftResult_ReadBatches_RecordsStayValidAfterResultDisposed()
    {
        MFTLibNative.Hooks._freeMftResult = FreeBuiltResult;
        var result = new MftResult(BuildResult(3));
        var batches = result.ReadBatches(2).ToList();
        result.Dispose();

        Assert.HasCount(2, batches);
        Assert.AreEqual("file0.txt", batches[0][0].FileName);
        Assert.AreEqual("file1.txt", batches[0][1].FileName);
        Assert.AreEqual("file2.txt", batches[1][0].FileName);
    }

    [TestMethod]
    public unsafe void MftResult_RootDirectory_ZeroLengthName_ReadsAsDot()
    {
        var entryBuf = (IntPtr)NativeMemory.AllocZeroed(MFTLibNative.NativeCompactEntrySize);
        var stringBuf = (IntPtr)NativeMemory.AllocZeroed(sizeof(char));

        try
        {
            var ptr = (byte*)entryBuf;
            Unsafe.WriteUnaligned(ptr, 5UL); // recordNumber = 5
            Unsafe.WriteUnaligned(ptr + 8, 5UL); // parent = 5
            Unsafe.WriteUnaligned(ptr + 16, 0UL); // stringOffset
            Unsafe.WriteUnaligned(ptr + 24, (uint)FileAttributes.Directory);
            Unsafe.WriteUnaligned(ptr + 28, (ushort)3); // flags = InUse | Directory
            Unsafe.WriteUnaligned(ptr + 30, (ushort)0); // zero-length name

            var result = new MftParseResult
            {
                TotalRecords = 1,
                UsedRecords = 1,
                Entries = entryBuf,
                EntryStrings = stringBuf,
                EntryStringUnits = 0,
                EntryStride = MFTLibNative.NativeCompactEntrySize
            };

            var resultPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MftParseResult>());
            Marshal.StructureToPtr(result, resultPtr, false);

            MFTLibNative.Hooks._freeMftResult = _ => { };

            using var stream = new MftResult(resultPtr);
            var record = stream.ReadBatches(1).First()[0];

            Assert.AreEqual(".", record.FileName);
            Assert.IsTrue(record.IsDirectory);
            Assert.IsTrue(record.InUse);
        }
        finally
        {
            NativeMemory.Free((void*)entryBuf);
            NativeMemory.Free((void*)stringBuf);
        }
    }

    [TestMethod]
    public void MftRecord_FileName_NoName_ReturnsEmpty()
    {
        var record = new MftRecord(0, 5, new MftRecordFields(1), fileName: null);
        Assert.AreEqual(string.Empty, record.FileName);
    }

    [TestMethod]
    public void MftRecord_FileAttributes_ReturnsStoredValue()
    {
        var fields = new MftRecordFields(1, FileAttributes.Hidden | FileAttributes.ReadOnly);
        var record = new MftRecord(0, 5, fields, "test.txt");
        Assert.AreEqual(FileAttributes.Hidden | FileAttributes.ReadOnly, record.FileAttributes);
    }
}
