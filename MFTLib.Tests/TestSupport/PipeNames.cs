using System.Buffers.Text;
using System.Text;

namespace MFTLib.Tests.TestSupport;

static class PipeNames
{
    /// <summary>
    ///     Bytes a Unix-domain socket path may hold: <c>sun_path</c> is 108 bytes on Linux and 104 on macOS, and ends
    ///     in a NUL.
    /// </summary>
    internal static readonly int UnixSocketPathBudget = OperatingSystem.IsMacOS() ? 103 : 107;

    /// <summary>.NET roots a bare Unix pipe name under temp behind this prefix.</summary>
    const string UnixPipePrefix = "CoreFxPipe_";

    /// <summary>
    ///     A pipe name no other test, run or process shares: the prefix, a dash and a fresh GUID. Use
    ///     <see cref="UniqueBrokerFrame" /> for names that travel in broker frames. Off Windows the socket path must fit
    ///     the budget, so an over-budget temp root fails here with the arithmetic instead of inside the test.
    ///     <paramref name="temporaryRoot" /> overrides the process temp path for the budget check.
    /// </summary>
    public static string Unique(string prefix, string? temporaryRoot = null)
    {
        var name = prefix + "-" + Guid.NewGuid().ToString("N");
        if (!OperatingSystem.IsWindows())
        {
            RequireWithinBudget(Path.Combine(temporaryRoot ?? Path.GetTempPath(), UnixPipePrefix + name));
        }

        return name;
    }

    /// <summary>
    ///     A pipe name for a pipe that never crosses the broker protocol. Off Windows it is a rooted 22-character Base64Url
    ///     GUID under temp, which .NET uses as the socket path without its <c>CoreFxPipe_</c> prefix, so nested isolated
    ///     temp roots fit; on Windows it is <see cref="Unique" />.
    ///     <paramref name="temporaryRoot" /> overrides the process temp path.
    /// </summary>
    public static string UniqueLocal(string prefix, string? temporaryRoot = null)
    {
        if (OperatingSystem.IsWindows())
        {
            return Unique(prefix, temporaryRoot);
        }

        var path = Path.Combine(temporaryRoot ?? Path.GetTempPath(), Base64Url.EncodeToString(Guid.NewGuid().ToByteArray()));
        RequireWithinBudget(path);
        return path;
    }

    /// <summary>
    ///     Verifies off Windows that a production broker-frame pipe name (<c>mft-</c> plus 8 Base64Url characters) fits
    ///     inside the Unix socket path budget under <paramref name="temporaryRoot" /> (or the process temp path),
    ///     throwing <see cref="InvalidOperationException" /> with the measured arithmetic when it does not.
    /// </summary>
    public static void RequireBrokerFrameWithinBudget(string? temporaryRoot = null)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = temporaryRoot ?? Path.GetTempPath();
        var socketPath = Path.Combine(root,
            UnixPipePrefix + BrokerFrame.PipeNamePrefix + new string('0', BrokerFrame.PipeNameSuffixLength));
        var length = Encoding.UTF8.GetByteCount(socketPath);
        if (length > UnixSocketPathBudget)
        {
            var rootBytes = Encoding.UTF8.GetByteCount(Path.TrimEndingDirectorySeparator(root));
            throw new InvalidOperationException(
                $"The broker frame fixes this pipe name, so its Unix socket path is {length} bytes against the {UnixSocketPathBudget}-byte budget; " +
                $"the temp root is {rootBytes} bytes and may be at most {rootBytes - (length - UnixSocketPathBudget)}. Shorten TMPDIR.");
        }
    }

    /// <summary>
    ///     Creates a unique production broker-frame pipe name after verifying the Unix socket path budget.
    /// </summary>
    public static string UniqueBrokerFrame(string? temporaryRoot = null)
    {
        RequireBrokerFrameWithinBudget(temporaryRoot);
        return BrokerFrame.CreatePipeName();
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
