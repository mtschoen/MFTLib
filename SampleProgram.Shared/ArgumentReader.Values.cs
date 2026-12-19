using System.Globalization;

#if SAMPLE_WATCH
namespace SampleProgram.Watch;
#elif VOLUME_ACCURACY
namespace VolumeAccuracy;
#else
namespace SampleProgram.Direct;
#endif

// The typed readers of the option reader: whole numbers, drive letters and positional arguments.
sealed partial class ArgumentReader
{
#if !VOLUME_ACCURACY
    internal
#endif
    long? Number(string name)
    {
        var text = Text(name);
        if (text is null)
        {
            return null;
        }

        if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }

        Error ??= $"Option {name} needs a whole number, not '{text}'.";
        return null;
    }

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

    /// <summary>Returns the positional arguments, after recording the first unknown option as the error.</summary>
    internal IReadOnlyList<string> Positionals()
    {
        var unknown = _remaining.Find(argument => argument.StartsWith("--", StringComparison.Ordinal));
        if (unknown is not null)
        {
            Error ??= $"Unknown option {unknown}.";
        }

        return _remaining;
    }
}
