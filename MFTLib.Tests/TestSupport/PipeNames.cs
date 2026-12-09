using System.Buffers.Text;
using System.Text;

namespace MFTLib.Tests.TestSupport;

static class PipeNames
{
    /// <summary>Bytes a Unix-domain socket path may hold: <c>sun_path</c> is 108 bytes and ends in a NUL.</summary>
    internal const int UnixSocketPathBudget = 107;

    /// <summary>.NET roots a bare Unix pipe name under temp behind this prefix.</summary>
    const string UnixPipePrefix = "CoreFxPipe_";

    /// <summary>
    ///     A pipe name no other test, run or process shares: the prefix, a dash and a fresh GUID. Use it for names that
    ///     travel in broker frames, which only accept this shape. On Linux the socket path must fit the budget, so an
    ///     over-budget temp root fails here with the arithmetic instead of inside the broker test.
    ///     <paramref name="temporaryRoot" /> overrides the process temp path for the budget check.
    /// </summary>
    public static string Unique(string prefix, string? temporaryRoot = null)
    {
        var name = prefix + "-" + Guid.NewGuid().ToString("N");
        if (OperatingSystem.IsLinux())
        {
            RequireWithinBudget(Path.Combine(temporaryRoot ?? Path.GetTempPath(), UnixPipePrefix + name));
        }

        return name;
    }

    /// <summary>
    ///     A pipe name for a pipe that never crosses the broker protocol. On Linux it is a rooted 22-character Base64Url
    ///     GUID under temp, which .NET uses as the socket path without its <c>CoreFxPipe_</c> prefix, so nested isolated
    ///     temp roots fit; elsewhere it is <see cref="Unique" />.
    ///     <paramref name="temporaryRoot" /> overrides the process temp path.
    /// </summary>
    public static string UniqueLocal(string prefix, string? temporaryRoot = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Unique(prefix, temporaryRoot);
        }

        var path = Path.Combine(temporaryRoot ?? Path.GetTempPath(), Base64Url.EncodeToString(Guid.NewGuid().ToByteArray()));
        RequireWithinBudget(path);
        return path;
    }

    static void RequireWithinBudget(string socketPath)
    {
        var length = Encoding.UTF8.GetByteCount(socketPath);
        if (length > UnixSocketPathBudget)
        {
            throw new InvalidOperationException(
                $"The Unix socket path '{socketPath}' is {length} bytes; the limit is {UnixSocketPathBudget}. Shorten TMPDIR.");
        }
    }
}
