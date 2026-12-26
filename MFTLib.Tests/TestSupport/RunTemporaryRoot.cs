using MFTLib.NativeInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.TestSupport;

/// <summary>
///     Gives the test run its own temp root and fails the run when a test leaves an <c>mftlib-</c> or
///     <c>broker-process-block-</c> entry behind in it. The root is private to this process, so other runs on
///     the machine cannot fail this one, and it is deleted when the run ends, leftovers included.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class RunTemporaryRoot
{
    static readonly string[] Variables = ["TEMP", "TMP", "TMPDIR"];
    static readonly string[] Prefixes = ["mftlib-", "broker-process-block-"];

    internal static string Current { get; private set; } = null!;

    [AssemblyInitialize]
    public static void Redirect(TestContext _)
    {
        // Short, because Unix socket paths under it have a length budget, and outside the guarded prefixes.
        Current = Path.Combine(AmbientTemporaryPath(), "mft-run-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Current);
        foreach (var variable in Variables)
        {
            Environment.SetEnvironmentVariable(variable, Current);
        }
    }

    // macOS keeps temp under /var, a link to /private/var. Tests compare paths they build with paths the library
    // resolved, so the run's root is the resolved spelling; tests about links make their own.
    static string AmbientTemporaryPath()
    {
        var path = Path.GetTempPath();
        return OperatingSystem.IsMacOS()
            ? PosixPath.RealPath(path, out var error) ?? throw new IOException($"realpath of {path} failed with errno {error}.")
            : path;
    }

    [AssemblyCleanup]
    public static void RequireNothingLeftBehind()
    {
        TempDirectory.DeleteDeferred();
        var leftovers = Leftovers(Current);
        try
        {
            Directory.Delete(Current, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A child process (a build server) can outlive the run and hold its own files here.
            Console.WriteLine($"The run's temp root {Current} could not be deleted: {exception.Message}");
        }

        if (leftovers.Count > 0)
        {
            throw new InvalidOperationException(
                $"The test run left {leftovers.Count} temp entries behind: {string.Join(", ", leftovers)}");
        }
    }

    /// <summary>The names of the entries directly under <paramref name="root" /> that a test should have removed.</summary>
    internal static IReadOnlyList<string> Leftovers(string root) =>
        Directory.EnumerateFileSystemEntries(root)
            .Select(entry => Path.GetFileName(entry))
            .Where(name => Prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();
}
