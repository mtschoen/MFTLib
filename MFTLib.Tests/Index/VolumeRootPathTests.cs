using System.Runtime.Versioning;
using MFTLib.Index;
using MFTLib.NativeInterop;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>
///     The drive-root path text (<c>X:\</c>) every site that renders a volume produces, pinned across both letter
///     cases so the sites cannot drift apart.
/// </summary>
[TestClass]
[DoNotParallelize]
public class VolumeRootPathTests
{
    [TestCleanup]
    public void Cleanup()
    {
        Kernel32.Hooks.ResetToDefaults();
        FileUtilities.Hooks.ResetToDefaults();
        if (OperatingSystem.IsWindows())
        {
            PlatformVolumeFacts.Hooks.ResetToDefaults();
        }
    }

    [TestMethod]
    [DataRow('c', @"C:\")]
    [DataRow('C', @"C:\")]
    [DataRow('z', @"Z:\")]
    [DataRow('Z', @"Z:\")]
    public void Resolve_VolumeRoot_HandsTheReaderTheDriveRootPath(char letter, string expected)
    {
        string? observed = null;
        var options = new FileIndexOptions
        {
            Root = new VolumeKey(letter),
            CacheMode = CacheMode.Disabled,
            BlockStore = MemoryBlockDirectory.Anonymous,
            VolumeFacts = (_, hostPath) =>
            {
                observed = hostPath;
                return new VolumeFacts(false, null, null, 0, true, DriveType.Fixed, null);
            }
        };

        RootResolution.Resolve(RootKind.PrepareOpenOptions(options));

        Assert.AreEqual(expected, observed);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [SupportedOSPlatform("windows")]
    [DataRow('c', @"C:\")]
    [DataRow('C', @"C:\")]
    [DataRow('z', @"Z:\")]
    public void PlatformRead_WhenTheProbeFails_FallsBackToTheDriveRootPath(char letter, string expected)
    {
        PlatformVolumeFacts.Hooks._readVolumePath = _ => throw new IOException("probe failed");

        var facts = PlatformVolumeFacts.Read(new VolumeKey(letter), expected);

        Assert.AreEqual(new VolumeFacts(true, new VolumeKey(letter), expected, 0, false, DriveType.Unknown, null), facts);
    }

    [TestMethod]
    [DataRow('c', @"C:\")]
    [DataRow('C', @"C:\")]
    [DataRow('z', @"Z:\")]
    [DataRow('Z', @"Z:\")]
    [SupportedOSPlatform("windows")]
    public void QueryMaximumRecommendedSize_AsksWindowsAboutTheDriveRootPath(char letter, string expected)
    {
        var observed = new List<string>();
        Kernel32.Hooks._getDiskSpaceInformation = (rootPath, out information) =>
        {
            observed.Add(rootPath);
            information = new DiskSpaceInformation
            {
                ActualTotalAllocationUnits = 100UL << 30,
                SectorsPerAllocationUnit = 1,
                BytesPerSector = 1
            };
            return 0;
        };

        UsnJournalSettings.QueryMaximumRecommendedSize(letter);

        CollectionAssert.AreEqual(new[] { expected }, observed);
    }

    [TestMethod]
    [DataRow('c', @"C:\")]
    [DataRow('z', @"Z:\")]
    public void GrowUsnJournal_AsksWindowsAboutTheDriveRootPathOfTheOpenVolume(char letter, string expected)
    {
        var observed = new List<string>();
        FileUtilities.Hooks._getVolumeHandle = _ => FakeVolumeHandle.Create();
        Kernel32.Hooks._getDiskSpaceInformation = (rootPath, out information) =>
        {
            observed.Add(rootPath);
            information = default;
            return 0;
        };

        using var volume = MftVolume.Open(letter);
        Assert.ThrowsExactly<InvalidOperationException>(() => volume.Journal.GrowUsnJournal(0x400000, 0x100000, false));

        CollectionAssert.AreEqual(new[] { expected }, observed);
    }

    [TestMethod]
    [DataRow('c', @"C:\")]
    [DataRow('C', @"C:\")]
    [DataRow('z', @"Z:\")]
    [DataRow('Z', @"Z:\")]
    public void RootDirectoryPath_IsTheUpperCaseLetterColonAndBackslash(char letter, string expected) =>
        Assert.AreEqual(expected, new VolumeKey(letter).RootDirectoryPath);

    [TestMethod]
    public void RootDirectoryPath_RejectsTheDefaultKey() =>
        Assert.ThrowsExactly<ArgumentException>(() => _ = default(VolumeKey).RootDirectoryPath);
}
