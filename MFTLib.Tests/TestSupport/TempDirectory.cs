using System.Collections.Concurrent;

namespace MFTLib.Tests.TestSupport;

sealed class TempDirectory : IDisposable
{
    static readonly ConcurrentBag<string> Deferred = [];

    public string Path { get; }

    public TempDirectory(string prefix = "mftlib-temp", bool create = true)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        if (create)
        {
            Directory.CreateDirectory(Path);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (DirectoryNotFoundException exception)
        {
            _ = exception;
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            // A just-unmapped block file can stay locked on Windows, and a timed retry did not release it: the
            // run retries once every test has finished (RunTemporaryRoot).
            Deferred.Add(Path);
        }
    }

    /// <summary>Deletes the directories that were locked when disposed; one still locked stays for the guard to name.</summary>
    internal static void DeleteDeferred()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        foreach (var path in Deferred.Where(Directory.Exists))
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"{path} is still locked: {exception.Message}");
            }
        }
    }
}
