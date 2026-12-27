using MFTLib.Index;
using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

/// <summary>A root must name the folder the caller named: one whose name Windows would rewrite is refused or read as is.</summary>
[TestClass]
public sealed class RootKeyUnrepresentableDirectoryTests
{
    const string ExtendedPrefix = @"\\?\";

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
    [DataRow(@"a\.\b", @"a\b")]
    [DataRow(@"dir..\.\sub", @"dir..\sub")]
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
}
