namespace MFTLib.Tests.TestSupport;

sealed class TempDirectory : IDisposable
{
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
        catch (IOException exception) when (OperatingSystem.IsWindows())
        {
            // A just-unmapped block file can stay locked on Windows. A timed retry is not the cure: in a full
            // run the one directory that hit it was still locked after four 25 ms retries, so it is left behind.
            _ = exception;
        }
    }
}
