using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>A root must name the folder the caller named: one whose name Windows would rewrite is refused or read as is.</summary>
[TestClass]
public sealed class RootKeyUnrepresentableDirectoryTests
{
    const string ExtendedPrefix = @"\\?\";

    public TestContext TestContext { get; set; } = null!;

    CancellationToken Token => TestContext.CancellationToken;

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow("dir \\")]
    [DataRow("dir..\\")]
    [DataRow("dir.\\")]
    [DataRow("dir./")]
    [DataRow("dir.\\\\")]
    [DataRow("dir.\\.")]
    [DataRow("dir .\\")]
    [DataRow("dir.\\sub")]
    public void FromDirectory_RejectsANameThatNormalizesToAnotherFolder(string name)
    {
        using var temp = new TempDirectory("mftlib-rootkey-spaced");
        var path = temp.Path + Path.DirectorySeparatorChar + name;

        Assert.ThrowsExactly<ArgumentException>(() => RootKey.FromDirectory(path));
        Assert.IsFalse(RootKey.TryParse(path, out var key));
        Assert.AreEqual(default(RootKey), key);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow("dir ")]
    [DataRow("dir.")]
    [DataRow("dir..")]
    public void FromDirectory_WithoutATrailingSeparator_NamesWhatWindowsNames(string name)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetTempPath());

        Assert.AreEqual(parent + @"\dir", RootKey.FromDirectory(parent + @"\" + name).ToString());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow("dir ")]
    [DataRow("dir.")]
    [DataRow("dir..")]
    public void FromDirectory_KeepsAnExtendedLengthNameWithOrWithoutATrailingSeparator(string name)
    {
        var path = ExtendedPrefix + Path.TrimEndingDirectorySeparator(Path.GetTempPath()) + @"\" + name;

        Assert.AreEqual(path, RootKey.FromDirectory(path).ToString());
        Assert.AreEqual(path, RootKey.FromDirectory(path + @"\").ToString());
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    [DataRow(@".\dir", "dir")]
    [DataRow(@"dir\.", "dir")]
    [DataRow(@"dir\.\", "dir")]
    [DataRow(@"other\..\dir\", "dir")]
    [DataRow(@"other.\..\dir", "dir")]
    [DataRow(@"dir\other.\..", "dir")]
    [DataRow(@"dir..\sub", @"dir..\sub")]
    [DataRow(@"dir \sub", @"dir \sub")]
    public void FromDirectory_ResolvesRelativeSegmentsAndKeepsNamesWindowsKeeps(string relative, string expected)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetTempPath()) + @"\";

        Assert.AreEqual(parent + expected, RootKey.FromDirectory(parent + relative).ToString());
    }

    [TestMethod]
    [OSCondition(ConditionMode.Exclude, OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public void FromDirectory_KeepsATrailingSpaceWhereTheFileSystemDoes()
    {
        using var temp = new TempDirectory("mftlib-rootkey-spaced");
        var spaced = Path.Combine(temp.Path, "dir ");

        var key = RootKey.FromDirectory(spaced + Path.DirectorySeparatorChar);

        Assert.AreEqual(spaced, key.ToString());
        Assert.IsTrue(RootKey.TryParse(key.ToString(), out var parsed));
        Assert.AreEqual(key, parsed);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [TestCategory("OsSpecific")]
    public async Task ExtendedLengthRoot_EndingInASpace_IndexesThatFolderAndNotItsSibling()
    {
        using var temp = new TempDirectory("mftlib-rootkey-spaced");
        var plain = Path.Combine(temp.Path, "dir");
        var spaced = ExtendedPrefix + plain + " ";
        Directory.CreateDirectory(plain);
        Directory.CreateDirectory(spaced);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(plain, "plain.txt"), "x", Token);
            await File.WriteAllTextAsync(spaced + "\\spaced.txt", "x", Token);
            var options = new FileIndexOptions
            {
                Root = RootKey.FromDirectory(spaced),
                Producer = ProducerSelection.WalkOnly,
                CacheMode = CacheMode.Disabled,
                BlockStore = MemoryBlockDirectory.Anonymous
            };

            await using var index = await FileIndex.OpenAsync(options, Token);

            Assert.HasCount(1, index.Search(new SearchQuery("spaced.txt"), Token));
            Assert.IsEmpty(index.Search(new SearchQuery("plain.txt"), Token));
        }
        finally
        {
            // The temporary directory's own removal cannot name a folder ending in a space.
            Directory.Delete(spaced, recursive: true);
        }
    }
}
