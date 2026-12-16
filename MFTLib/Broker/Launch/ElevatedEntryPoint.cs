namespace MFTLib;

/// <summary>
///     Shared dispatch for the elevated broker child process. When the process was
///     relaunched with <c>--broker</c>, <see cref="RunBrokerIfRequested(string[])" /> parses the arguments,
///     runs the broker session and then ends the process (exit code 0, or 1 when the pipe or the
///     diagnostics arguments are rejected), so the call does not return. A normal launch does not pass <c>--broker</c> and returns <c>false</c>.
/// </summary>
public static class ElevatedEntryPoint
{
    /// <summary>
    ///     Dispatch the <c>--broker</c> flag in <paramref name="arguments" />, if present, by running the
    ///     elevated broker, which ends the process instead of returning. Returns <c>false</c> for a normal
    ///     launch. The caller passes the full process arguments; a leading executable path (as in
    ///     <see cref="System.Environment.GetCommandLineArgs" />) is simply skipped because it matches
    ///     no flag.
    ///     With <c>--diag</c>, <c>--diag-log</c> must be a normalized, fully qualified path
    ///     (on Windows rooted on a drive letter, as <c>X:\</c> or <c>\\?\X:\</c>; device, UNC and every other root is refused)
    ///     named <c>broker-diagnostics.&lt;role&gt;.log</c>, with a nonempty role containing only
    ///     ASCII letters, digits, dash and underscore, that does not name an existing directory, without
    ///     invalid characters or reserved directory names in the ordinary Windows namespace.
    ///     Extended-length Windows paths allow literal reserved names. Rejected arguments exit
    ///     with code 1 without running the broker. Broker diagnostics output is exclusively created at
    ///     <c>broker-diagnostics.broker.log</c>; an already occupied broker output path suppresses file
    ///     diagnostics rather than rejecting an otherwise valid session.
    /// </summary>
    /// <param name="arguments">The process arguments.</param>
    /// <returns><c>false</c> for a normal launch; the broker path ends the process and does not return.</returns>
    public static bool RunBrokerIfRequested(string[] arguments)
    {
        return RunBrokerIfRequested(arguments, new DefaultElevatedEntryRunner().RunBroker, Environment.Exit);
    }

    /// <summary>
    ///     Internal dispatch allowing tests to supply a broker-body action and exit handler. The exit action handles
    ///     rejected diagnostics arguments before broker entry; valid dispatch invokes <paramref name="runBroker" />.
    /// </summary>
    /// <param name="arguments">The process arguments.</param>
    /// <param name="runBroker">The broker-body action to invoke with the control pipe name when arguments are valid.</param>
    /// <param name="exitProcess">Called with exit code 1 when diagnostics arguments are rejected before broker entry.</param>
    /// <returns><c>true</c> when the broker child was handled, including rejected diagnostics arguments.</returns>
    internal static bool RunBrokerIfRequested(string[] arguments, Action<string?> runBroker,
        Action<int> exitProcess)
    {
        if (!HasFlag(arguments, "--broker"))
        {
            return false;
        }

        // The broker is reactive: volumes, pipe names, cursors and section names
        // arrive over the control pipe, so it needs only that pipe's name.
        // --diag turns on frame tracing in the elevated child too (a runas
        // launch does not reliably inherit the MFTLIB_BROKER_DIAG env var).
        // --diag-log carries the client process's log path and its directory,
        // --diag-include-self the opt-in to keep the logs' own journal
        // entries, for the same reason. Without --diag they are meaningless:
        // diagnostics are off, so nothing is filtered anyway.
        BrokerDiagnostics.Dependencies.AcceptEnvironmentOptIn = false;
        if (HasFlag(arguments, "--diag"))
        {
            var clientLogPath = FindOption(arguments, "--diag-log");
            var logDirectory = DiagnosticsDirectory(clientLogPath);
            if (logDirectory == null)
            {
                exitProcess(1);
                return true;
            }

            BrokerDiagnostics.EnableBroker(logDirectory);
            BrokerDiagnostics.ClientLogPath = clientLogPath;
            BrokerDiagnostics.IncludeSelfEntries = HasFlag(arguments, "--diag-include-self");
        }

        runBroker(FindOption(arguments, "--pipe"));
        return true;
    }

    // The existing absolute log path transports the directory across runas as well as
    // identifying the client's file for journal self-filtering. Never resolve a relative path here.
    static string? DiagnosticsDirectory(string? path)
    {
        // The root is judged on the text alone, before anything touches the file system,
        // so a UNC or device path never reaches Directory.Exists or the network.
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            !HasAcceptedRoot(path, OperatingSystem.IsWindows()) ||
            path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            !BrokerDiagnostics.IsValidLogFileName(Path.GetFileName(path)) || Directory.Exists(path))
        {
            return null;
        }

        try
        {
            if (!string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal))
            {
                return null;
            }

            // Extended-length Windows paths skip normalization, so validate their components too.
            var restrictReservedNames = OperatingSystem.IsWindows() &&
                                        !path.StartsWith(@"\\?\", StringComparison.Ordinal);
            var components = path[Path.GetPathRoot(path.AsSpan()).Length..]
                .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return components.Any(component => component is "." or ".." ||
                       component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                       (restrictReservedNames && IsReservedDirectoryName(component)))
                ? null
                : Path.GetDirectoryName(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or
                                         IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    // On Windows only a drive-letter root is accepted: X:\ or the extended \\?\X:\. Every other
    // root (device namespace, UNC, GLOBALROOT, volume GUID, NT object path) names something other
    // than a local file, and in those forms the component checks never see the device or share.
    internal static bool HasAcceptedRoot(string path, bool windows)
    {
        if (!windows)
        {
            return true;
        }

        var extended = path.StartsWith(@"\\?\", StringComparison.Ordinal);
        var drive = extended ? path.AsSpan(4) : path.AsSpan();
        return drive.Length >= 3 && char.IsAsciiLetter(drive[0]) && drive[1] == ':' &&
               (drive[2] == '\\' || (!extended && drive[2] == '/'));
    }

    static bool IsReservedDirectoryName(string component)
    {
        var name = component.Split('.')[0].TrimEnd(' ');
        return name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
               (name.Length == 4 &&
               (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               (name[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3'));
    }

    // Return the value following the first occurrence of name, or null if absent / last.
    static string? FindOption(string[] arguments, string name)
    {
        var index = Array.IndexOf(arguments, name);
        return index >= 0 && index < arguments.Length - 1 ? arguments[index + 1] : null;
    }

    static bool HasFlag(string[] arguments, string name)
    {
        return Array.IndexOf(arguments, name) >= 0;
    }
}
