using System.Globalization;

namespace SampleProgram.Direct;

sealed partial class ArgumentReader
{
    internal int? Integer(string name)
    {
        var value = Number(name);
        if (value > int.MaxValue)
        {
            Error ??= $"Option {name} must be at most {int.MaxValue}.";
            return null;
        }

        return (int?)value;
    }

    internal DateTime? Date(string name)
    {
        var text = Text(name);
        if (text is null)
        {
            return null;
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value))
        {
            return value;
        }

        Error ??= $"Option {name} needs a date such as 2026-10-01, not '{text}'.";
        return null;
    }

    /// <summary>A drive token is one letter, or one letter and a colon; an empty or longer token is not a drive.</summary>
    internal static bool IsRoot(string text)
    {
        return text.Length is 1 or 2 && char.IsAsciiLetter(text[0]) && (text.Length == 1 || text[1] == ':');
    }
}
