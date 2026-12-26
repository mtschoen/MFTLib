using System.Diagnostics.CodeAnalysis;

namespace MFTLib.Index;

/// <summary>
///     Identifies an indexed root as either an NTFS volume or a normalized directory path.
///     The default value is invalid.
/// </summary>
[SuppressMessage("Design", "CA1036",
    Justification = "The owner-specified public surface exposes ordering through IComparable<RootKey>.CompareTo only.")]
public readonly record struct RootKey : IComparable<RootKey>
{
    enum Kind : byte { Volume = 1, Directory = 2 }

    internal const int MaximumTextUnits = (BlockLayout.HeaderRegionBytes - BlockLayout.HeaderFieldBytes - sizeof(ushort)) / sizeof(char);

    readonly Kind _kind;
    readonly VolumeKey _volume;
    readonly string? _directory;

    RootKey(VolumeKey volume)
    {
        _kind = Kind.Volume;
        _volume = volume;
        _directory = null;
    }

    RootKey(string directory)
    {
        _kind = Kind.Directory;
        _volume = default;
        _directory = directory;
    }

    /// <summary>Whether this key identifies a volume rather than a directory.</summary>
    public bool IsVolume => _kind == Kind.Volume;

    /// <summary>Gets the volume when this is a volume key; otherwise returns false and the default volume.</summary>
    public bool TryGetVolume(out VolumeKey volume)
    {
        volume = _kind == Kind.Volume ? _volume : default;
        return _kind == Kind.Volume;
    }

    /// <summary>Creates a key from a fully qualified directory path, detecting a Windows volume root.</summary>
    /// <exception cref="ArgumentException">
    ///     The path is blank, relative, not well-formed UTF-16, longer than 1,981 UTF-16 code units after normalization,
    ///     or normalizes to text that names another folder. On Windows a last name ending in a space or a period, followed
    ///     by a separator, does that, and so does any earlier name ending in a single period; the extended-length form
    ///     (<c>\\?\C:\...</c>) names such a folder. The key keeps that form; entry paths render without the prefix. A last name with no separator after it loses its final spaces and
    ///     periods without an exception, as in every Windows program.
    /// </exception>
    public static RootKey FromDirectory(string path) => FromDirectory(path, out _);

    internal static RootKey FromDirectory(string path, out string normalizedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("The root directory path must be fully qualified.", nameof(path));
        }

        normalizedPath = Normalize(path);
        if (!WellFormedText.IsWellFormed(normalizedPath))
        {
            throw new ArgumentException("The root directory path must be well-formed UTF-16.", nameof(path));
        }
        if (normalizedPath.Length > MaximumTextUnits)
        {
            throw new ArgumentException(
                $"The normalized root directory path cannot exceed {MaximumTextUnits} UTF-16 code units.", nameof(path));
        }

        if (!string.Equals(Normalize(normalizedPath), normalizedPath, StringComparison.Ordinal) ||
            LosesAPeriod(path, normalizedPath))
        {
            throw new ArgumentException(
                "The root directory path cannot be kept as named: Windows drops the spaces or periods that end one of " +
                "its names. Use the extended-length (\\\\?\\) form.", nameof(path));
        }

        return OperatingSystem.IsWindows() && VolumeKey.TryParse(normalizedPath, out var volume)
            ? new RootKey(volume)
            : new RootKey(normalizedPath);
    }

    /// <summary>
    ///     Whether normalizing dropped the single period that ends a name followed by a separator (<c>dir.\</c> becomes
    ///     <c>dir\</c>), which the normalized text no longer shows. A name that a later <c>..</c> removes does not count.
    /// </summary>
    static bool LosesAPeriod(string path, string normalizedPath)
    {
        // An extended-length path is never rewritten, so it always leaves here.
        if (!OperatingSystem.IsWindows() ||
            string.Equals(Path.TrimEndingDirectorySeparator(path), normalizedPath, StringComparison.Ordinal))
        {
            return false;
        }

        var losses = new Stack<bool>();
        var remaining = path.AsSpan(Path.GetPathRoot(path.AsSpan()).Length);
        for (var end = remaining.IndexOfAny('\\', '/'); end >= 0; end = remaining.IndexOfAny('\\', '/'))
        {
            var name = remaining[..end];
            remaining = remaining[(end + 1)..];
            if (name is "..")
            {
                losses.TryPop(out _);
            }
            else if (name is not ("" or "."))
            {
                losses.Push(name is [.., not '.', '.']);
            }
        }

        if (remaining is "..")
        {
            losses.TryPop(out _);
        }

        return losses.Contains(true);
    }

    static string Normalize(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (PathTooLongException exception)
        {
            // Windows refuses a very long path before the key's own length limit can be judged.
            throw new ArgumentException("The root directory path is too long for this platform.", nameof(path), exception);
        }
    }

    /// <summary>Parses a volume spec as a volume or any other valid full path as a normalized directory.</summary>
    public static bool TryParse(string? text, out RootKey result)
    {
        if (VolumeKey.TryParse(text, out var volume))
        {
            result = new RootKey(volume);
            return true;
        }

        if (text is null)
        {
            result = default;
            return false;
        }

        try
        {
            result = FromDirectory(text);
            return true;
        }
        catch (ArgumentException)
        {
            result = default;
            return false;
        }
    }

    /// <summary>Widens a volume key to an index root key without validation or conversion of its letter.</summary>
    public static implicit operator RootKey(VolumeKey volume) => new(volume);

    /// <summary>Returns the volume letter or normalized directory path. Rejects the default key.</summary>
    public override string ToString() => _directory is { } directory ? directory
        : _kind == Kind.Volume ? _volume.ToString()
        : throw new ArgumentException("The default root key is invalid.");

    /// <summary>Orders volumes by letter before directories by ordinal path text.</summary>
    public int CompareTo(RootKey other)
    {
        Validated();
        other.Validated();
        if (_kind != other._kind)
        {
            return _kind == Kind.Volume ? -1 : 1;
        }

        return _kind == Kind.Volume
            ? _volume.Letter.CompareTo(other._volume.Letter)
            : string.CompareOrdinal(_directory, other._directory);
    }

    /// <summary>Compares volume letters or directory paths under the platform's directory case policy.</summary>
    public bool Equals(RootKey other)
    {
        if (_kind != other._kind)
        {
            return false;
        }

        return _kind switch
        {
            Kind.Volume => _volume.Equals(other._volume),
            Kind.Directory => string.Equals(_directory, other._directory, DirectoryPathPolicy.Comparison),
            _ => true
        };
    }

    /// <summary>Returns a hash consistent with the volume or platform directory comparison.</summary>
    public override int GetHashCode() => _kind switch
    {
        Kind.Volume => _volume.GetHashCode(),
        Kind.Directory when _directory is not null => DirectoryPathPolicy.Comparer.GetHashCode(_directory),
        _ => 0
    };

    internal RootKey Validated()
    {
        switch (_kind)
        {
            case Kind.Volume:
                _volume.Validated();
                break;
            case Kind.Directory:
                break;
            default:
                throw new ArgumentException("The default root key is invalid.");
        }

        return this;
    }
}
