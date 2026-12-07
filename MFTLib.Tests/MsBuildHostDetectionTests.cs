using MFTLib.Tests.TestSupport;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests;

[TestClass]
public class MsBuildHostDetectionTests
{
    [TestMethod]
    public void TrackedMSBuildFiles_DoNotReadTheOsEnvironmentVariable()
    {
        var files = RepositoryFiles.Git("ls-files", "*.csproj", "*.props", "*.targets")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.IsNotEmpty(files, "No tracked MSBuild files were found.");

        var offenders = files
            .Where(file => File.ReadAllText(Path.Combine(RepositoryFiles.Root, file)).Contains("$(OS)", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.IsEmpty(offenders,
            "MSBuild reads $(OS) from the process environment, which a stripped environment (review worktree setup) does not define, " +
            "so Windows-only items such as the native parse demo copy silently vanish. Use $(MFTLibHostIsWindows): " +
            string.Join(", ", offenders));
    }
}
