namespace MFTLib.Index;

static class DirectoryPathPolicy
{
    internal static bool? _caseSensitiveOverride;

    internal static bool IsCaseSensitive => _caseSensitiveOverride ?? !OperatingSystem.IsWindows();

    internal static StringComparison Comparison =>
        IsCaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    internal static StringComparer Comparer =>
        IsCaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}
