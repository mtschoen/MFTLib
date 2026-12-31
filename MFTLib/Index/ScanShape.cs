using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MFTLib.Index;

/// <summary>
///     The 64-bit identity of the options that shaped a block's rows, stored at header offset 88 and compared
///     on warm start after the cache tag. It is the first eight bytes, read little-endian, of SHA-256 over a
///     canonical encoding that depends on the producer; <c>docs/index-format.md</c> specifies both forms.
///     Every integer is little-endian, every name or path string is its UTF-8 byte count as a u32 followed by
///     the bytes, and every regex pattern is its UTF-16 code-unit count as a u32 followed by the little-endian
///     code units and its <see cref="RegexOptions" /> as a u32.
/// </summary>
static class ScanShape
{
    /// <summary>The shape a root's block must carry under the given admitted options.</summary>
    /// <param name="root">The resolved root, which retains the configured key and names the walk's final directory.</param>
    /// <param name="options">The admitted index options.</param>
    /// <returns>The expected scan shape.</returns>
    public static ulong For(ResolvedRoot root, FileIndexOptions options) =>
        root.Kind == RootKind.DirectoryWalk
            ? ForWalk(options.DirectoryWalk, root.Root, root.RootDirectory)
            : ForMft(options.MftSource?.IncludeFreed ?? false);

    /// <summary>The MFT producer, freed-record inclusion and the one-row-per-link layout.</summary>
    /// <param name="includeFreed">Whether freed records were written.</param>
    /// <returns>The scan shape.</returns>
    public static ulong ForMft(bool includeFreed)
    {
        var buffer = new ArrayBufferWriter<byte>();
        WriteUInt32(buffer, (uint)ProducerKind.Mft);
        WriteFlag(buffer, includeFreed);
        WriteFlag(buffer, true); // One row per non-DOS name.
        return Digest(buffer);
    }

    /// <summary>
    ///     The shape of a walk block: producer kind, then the walk options, keeping the configured-root
    ///     pruned paths rebased onto <paramref name="rootDirectory" />.
    /// </summary>
    /// <param name="walk">The admitted walk options.</param>
    /// <param name="configuredRoot">The root key the consumer configured.</param>
    /// <param name="rootDirectory">The root's resolved directory.</param>
    /// <returns>The scan shape.</returns>
    public static ulong ForWalk(DirectoryWalkOptions walk, RootKey configuredRoot, string rootDirectory)
    {
        var buffer = new ArrayBufferWriter<byte>();
        WriteUInt32(buffer, (uint)ProducerKind.Walk);
        WriteStrings(buffer, walk.PrunedDirectoryNames.Select(FoldForVolume));
        WriteUInt32(buffer, (uint)walk.PrunedDirectoryAttributes);
        WriteFlag(buffer, walk.PruneDotDirectories);
        WriteStrings(buffer, walk.PathsWithin(configuredRoot, rootDirectory).Select(FoldForVolume));
        WritePatterns(buffer, walk.PrunedDirectoryNamePatterns);
        return Digest(buffer);
    }

    static string FoldForVolume(string value) => DirectoryPathPolicy.IsCaseSensitive ? value : value.ToUpperInvariant();

    static void WriteStrings(ArrayBufferWriter<byte> buffer, IEnumerable<string> values)
    {
        var canonical = values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        WriteUInt32(buffer, (uint)canonical.Length);
        foreach (var value in canonical)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            WriteUInt32(buffer, (uint)bytes.Length);
            buffer.Write(bytes);
        }
    }

    static void WritePatterns(ArrayBufferWriter<byte> buffer, IReadOnlyCollection<Regex> patterns)
    {
        var canonical = patterns
            .Select(pattern => (Text: pattern.ToString(), Options: (uint)pattern.Options))
            .Distinct()
            .OrderBy(pair => pair.Text, StringComparer.Ordinal)
            .ThenBy(pair => pair.Options)
            .ToArray();

        WriteUInt32(buffer, (uint)canonical.Length);
        foreach (var (text, options) in canonical)
        {
            WriteUInt32(buffer, (uint)text.Length);
            var span = buffer.GetSpan(text.Length * sizeof(char));
            for (var index = 0; index < text.Length; index++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(index * sizeof(char), sizeof(char)), text[index]);
            }

            buffer.Advance(text.Length * sizeof(char));
            WriteUInt32(buffer, options);
        }
    }

    static void WriteUInt32(ArrayBufferWriter<byte> buffer, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.GetSpan(sizeof(uint)), value);
        buffer.Advance(sizeof(uint));
    }

    static void WriteFlag(ArrayBufferWriter<byte> buffer, bool value)
    {
        buffer.GetSpan(1)[0] = value ? (byte)1 : (byte)0;
        buffer.Advance(1);
    }

    static ulong Digest(ArrayBufferWriter<byte> buffer) =>
        BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(buffer.WrittenSpan));
}
