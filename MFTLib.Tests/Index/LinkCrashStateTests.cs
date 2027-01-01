using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static MFTLib.Tests.TestSupport.LinkBlocks;

namespace MFTLib.Tests.Index;

/// <summary>The header state that makes a link change safe across a crash: the note, the open mark and the change bracket.</summary>
[TestClass]
public sealed class LinkCrashStateTests : IDisposable
{
    static readonly UsnJournalCursor Position = new(0xABC, 101);

    readonly MemoryBlockDirectory _directory = new("mftlib-link-crash");
    readonly TempDirectory _disk = new("mftlib-link-mark");

    /// <summary>The block a hook of the test reads; released after the test, so no hook outlives it.</summary>
    BlockFile? _observed;

    public void Dispose()
    {
        _observed?.Dispose();
        _directory.Dispose();
        _disk.Dispose();
    }

    BlockFile Observe(string? path = null) => _observed = Create(path: path);

    string BlockPath => TestBlocks.CanonicalPath(_directory.Path, new VolumeKey('T'), 0x0BADF00D);

    BlockFile? Reopen(out BlockValidationResult? validation) =>
        BlockFile.Open(MemoryBlockDirectory.StoreFor(BlockPath)!, BlockPath, 0x0BADF00D, out validation);

    void Seed(Action<BlockFile, BlockWriter> change)
    {
        using var block = Create(path: BlockPath);
        change(block, new BlockWriter(block));
        block.Flush(null);
    }

    [TestMethod]
    [DataRow(101L, false)]
    [DataRow(101L, true)]
    [DataRow(0L, false)]
    [DataRow(long.MaxValue - 1, true)]
    public void TheNote_RoundTripsThroughTheFileWithItsPosition(long usn, bool isAdd)
    {
        var note = new LinkChangeNote(usn, isAdd ? LinkChangeKind.Added : LinkChangeKind.Removed);
        Seed((_, writer) =>
        {
            Assert.IsNull(writer.LinkChange);
            writer.NoteLinkChange(Position with { NextUsn = usn }, note);
        });

        using var reopened = Reopen(out _);

        Assert.AreEqual(note, new BlockWriter(reopened!).LinkChange);
        Assert.AreEqual(Position with { NextUsn = usn }, reopened!.Header.JournalCursor);
    }

    [TestMethod]
    public void ANoteWithNoUsn_IsRefusedAndStoresNothing()
    {
        using var block = Create();
        var writer = new BlockWriter(block);

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            writer.NoteLinkChange(Position, new LinkChangeNote(-1, LinkChangeKind.Added)));

        Assert.IsNull(writer.LinkChange);
        Assert.AreEqual(default, block.Header.JournalCursor);
    }

    [TestMethod]
    public void AGrownCopy_CarriesTheNoteAndTheOpenMark()
    {
        using var source = Create();
        var writer = new BlockWriter(source);
        writer.NoteLinkChange(Position, new LinkChangeNote(101, LinkChangeKind.Added));
        writer.MarkOpenForThisBoot();
        using var target = TestBlocks.Create(producer: ProducerKind.Mft, slotCapacity: 8192, namePoolCapacity: 1 << 20,
            linkCapacity: 64);

        BlockCopier.Copy(source, target, buildPostings: true, CancellationToken.None);

        Assert.AreEqual(writer.LinkChange, new BlockWriter(target).LinkChange);
        Assert.AreEqual(BootIdentity.Current, target.Header.OpenBootIdentity);
    }

    [TestMethod]
    public void ABlockMarkedOpen_ReopensOnlyWhenTheCurrentBootIsKnown()
    {
        var currentBoot = BootIdentity.Current;
        Assert.AreNotEqual(0ul, currentBoot);
        Seed((_, writer) => writer.MarkOpenForThisBoot());

        using var reopened = Reopen(out var validation);
        if (currentBoot == BootIdentity.Unknown)
        {
            Assert.IsNull(reopened);
            Assert.AreEqual(BlockValidationResult.Incomplete, validation);
            return;
        }

        Assert.IsNull(validation);
        Assert.IsNotNull(reopened);
        Assert.AreEqual(currentBoot, reopened.Header.OpenBootIdentity);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Different known boot")]
    [DataRow(true, DisplayName = "Unknown stored boot")]
    public void ABlockMarkedOpenByAnUnverifiableBoot_IsRejected(bool unknownStoredBoot)
    {
        var differentBoot = BootIdentity.Current == 1 ? 2ul : 1ul;
        var storedBoot = unknownStoredBoot ? BootIdentity.Unknown : differentBoot;
        Seed((block, _) => block.Header.OpenBootIdentity = storedBoot);

        using var reopened = Reopen(out var validation);

        Assert.IsNull(reopened);
        Assert.AreEqual(BlockValidationResult.Incomplete, validation);
    }

    [TestMethod]
    public void ABlockClosedCleanly_CarriesNoMark()
    {
        Seed((_, writer) =>
        {
            writer.MarkOpenForThisBoot();
            writer.MarkClosed();
        });

        using var reopened = Reopen(out var validation);

        Assert.IsNull(validation);
        Assert.AreEqual(0ul, reopened!.Header.OpenBootIdentity);
    }

    [TestMethod]
    public void OnDisk_TheMarkIsCommittedBeforeItReturns_AndClearedOnlyAfterTheBlockIs()
    {
        var block = Observe(TestBlocks.CanonicalPath(_disk.Path, new VolumeKey('T'), 0x0BADF00D));
        var writer = new BlockWriter(block);
        var steps = new List<string>();
        block.Hooks._flushViewRange = (_, end) =>
        {
            steps.Add($"{(end == BlockLayout.HeaderRegionBytes ? "header" : "block")}:{block.Header.OpenBootIdentity != 0}");
            return 0;
        };
        block.Hooks._synchronizeViewRange = (_, end, _) => block.Hooks._flushViewRange(0, end);
        block.Hooks._flushFile = () => steps.Add($"commit:{block.Header.OpenBootIdentity != 0}");

        writer.MarkOpenForThisBoot();
        CollectionAssert.AreEqual(new[] { "header:True", "commit:True" }, steps);
        steps.Clear();
        writer.MarkClosed();

        CollectionAssert.AreEqual(new[] { "block:True", "commit:True", "header:False" }, steps);
    }

    [TestMethod]
    public void AnUnknownBoot_NeverMatches()
    {
        Assert.IsTrue(BootIdentity.IsLeftOpenByAnotherBoot(BootIdentity.Unknown));
        Assert.IsFalse(BootIdentity.IsLeftOpenByAnotherBoot(0));
        Assert.IsFalse(BootIdentity.IsLeftOpenByAnotherBoot(BootIdentity.Current == BootIdentity.Unknown ? 0 : BootIdentity.Current));
        Assert.AreEqual(BootIdentity.Unknown, BootIdentity.FromBootUuidText("not an identifier"));
        var first = BootIdentity.FromBootUuidText("6d8d9b3c-1f0a-4d2e-9f6b-0c1d2e3f4a5b\n");
        Assert.AreEqual(first, BootIdentity.FromBootUuidText("6d8d9b3c-1f0a-4d2e-9f6b-0c1d2e3f4a5b"));
        Assert.AreNotEqual(first, BootIdentity.FromBootUuidText("7d8d9b3c-1f0a-4d2e-9f6b-0c1d2e3f4a5b"));
        Assert.AreNotEqual(0ul, first);
        Assert.AreEqual(BootIdentity.Unknown ^ 2, BootIdentity.FromBootUuidText("ffffffff-ffff-ffff-0000-000000000000"));
    }

    [TestMethod]
    public void CurrentBoot_IsKnownOnSupportedHosts()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            Assert.AreNotEqual(0ul, BootIdentity.Current);
            Assert.AreNotEqual(BootIdentity.Unknown, BootIdentity.Current);
        }
    }

    [TestMethod]
    [DataRow(true, false, false, 11ul, DisplayName = "Windows")]
    [DataRow(false, true, false, 13ul, DisplayName = "Linux")]
    [DataRow(false, false, true, 5ul, DisplayName = "macOS")]
    [DataRow(false, false, false, BootIdentity.Unknown, DisplayName = "Unsupported host")]
    public unsafe void Read_SelectsTheHostBootIdentity(bool isWindows, bool isLinux, bool isMacOs, ulong expected)
    {
        Assert.AreEqual(expected, BootIdentity.Read(isWindows, isLinux, isMacOs, () => 11, () => 13,
            (_, buffer, length, _, _) => CopySysctlText("00000004-0000-0000-0000-000000000000\0", buffer, length)));
    }

    [TestMethod]
    [DataRow("00000004-0000-0000-0000-000000000000\0", 5ul)]
    [DataRow("00000008-0000-0000-0000-000000000000\0\0", 9ul)]
    public unsafe void ReadMacOs_FoldsTheBootUuid(string text, ulong expected)
    {
        var actual = BootIdentity.ReadMacOs((name, buffer, length, replacement, replacementLength) =>
        {
            Assert.IsTrue(new ReadOnlySpan<byte>(name, "kern.bootsessionuuid\0"u8.Length)
                .SequenceEqual("kern.bootsessionuuid\0"u8));
            Assert.IsTrue(replacement == null);
            Assert.AreEqual((nuint)0, replacementLength);
            return CopySysctlText(text, buffer, length);
        });

        Assert.AreEqual(expected, actual);
        Assert.AreEqual(BootIdentity.FromBootUuidText(text.TrimEnd('\0')), actual);
    }

    [TestMethod]
    [DataRow(-1, 37, "00000004-0000-0000-0000-000000000000\0", DisplayName = "Sysctl failed")]
    [DataRow(0, 0, "00000004-0000-0000-0000-000000000000\0", DisplayName = "Empty response")]
    [DataRow(0, 65, "00000004-0000-0000-0000-000000000000\0", DisplayName = "Oversized response")]
    [DataRow(0, 4, "bad\0", DisplayName = "Invalid UUID")]
    public unsafe void ReadMacOs_RejectsAnUnusableResponse(int status, int returnedLength, string text)
    {
        var actual = BootIdentity.ReadMacOs((_, buffer, length, _, _) =>
        {
            CopySysctlText(text, buffer, length);
            *length = (nuint)returnedLength;
            return status;
        });

        Assert.AreEqual(BootIdentity.Unknown, actual);
    }

    static unsafe int CopySysctlText(string text, byte* buffer, nuint* length)
    {
        *length = (nuint)System.Text.Encoding.ASCII.GetBytes(text, new Span<byte>(buffer, (int)*length));
        return 0;
    }

    [TestMethod]
    public void APostingIsStoredBeforeTheBracketOpens_WhichClosesAfterEachChange()
    {
        var block = Observe();
        var writer = new BlockWriter(block);
        writer.Hooks._beforePostingAppend = _ =>
        {
            Assert.AreEqual(0u, block.LinkRowCount);
            Assert.AreEqual(0u, block.Header.LinkChangeInProgress, "a posting without its row is harmless");
        };

        writer.AddLink(FirstFile, "one");

        Assert.AreEqual(0u, block.Header.LinkChangeInProgress);
        writer.Hooks._beforePostingAppend = null;
        Accept(writer.MarkTombstone(LinkLayout.FirstRowIndex));
        Assert.AreEqual(0u, block.Header.LinkChangeInProgress);
    }

    [TestMethod]
    public void AChangeCutShort_RejectsTheBlockAtTheNextOpen()
    {
        Seed((block, writer) =>
        {
            writer.AddLink(FirstFile, "one");
            block.Header.LinkChangeInProgress = 1;
        });

        Assert.IsNull(Reopen(out var validation));

        Assert.AreEqual(BlockValidationResult.InconsistentRegions, validation);
    }

    [TestMethod]
    public void LinksWrittenToAFile_ReadBackAfterReopening()
    {
        Seed((_, writer) =>
        {
            writer.AddLink(FirstFile, "one");
            Accept(writer.MarkTombstone(writer.AddLink(FirstFile, "two")));
        });

        using var reopened = Reopen(out var validation);

        Assert.IsNull(validation);
        AssertSound(reopened!);
        var writer = new BlockWriter(reopened!);
        Assert.AreEqual("one", reopened!.NameOf(writer.LinksOf(FirstFile).Single()));
        Assert.AreEqual(LinkLayout.FirstRowIndex + 1, writer.AddLink(FirstFile, "reuses the free slot"));
    }
}
