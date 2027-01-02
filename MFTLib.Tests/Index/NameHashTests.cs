using System.Runtime.InteropServices;
using System.Text;
using MFTLib.Index;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MFTLib.Tests.Index;

[TestClass]
public class NameHashTests
{
    static ulong ReferenceHash(string name)
    {
        var hash = 14695981039346656037UL;
        for (var index = 0; index < name.Length;)
        {
            var consumed = NameFolding.FoldNext(name, index, out var first, out var second);
            var units = consumed == 2 ? new[] { first, second } : new[] { first };
            foreach (var unit in units)
            {
                hash = unchecked((hash ^ (byte)unit) * 1099511628211UL);
                hash = unchecked((hash ^ (byte)(unit >> 8)) * 1099511628211UL);
            }

            index += consumed;
        }

        return hash;
    }

    static IEnumerable<string> HashInputs()
    {
        yield return "";
        for (var unit = 0; unit < 128; unit++)
        {
            yield return ((char)unit).ToString();
        }

        yield return "Makefile";
        yield return "README.md";
        yield return "aZ09_-.{|}~`@[\\]^ \u007F\u0000";
        yield return "abcdefghijklmnopqrstuvwxyz";
        yield return "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        yield return "café";
        yield return "ßetaıİ";
        yield return "中文abc";
        yield return "a😀B";
        yield return "𐐨";
        yield return "𐐀𐐨";
        yield return "\uD800a\uDC00b";
        yield return "ab\uD800";
        yield return "\uDC00";
    }

    [TestMethod]
    public void Compute_Span_MatchesReferenceFoldForBroadInputs()
    {
        foreach (var input in HashInputs())
        {
            Assert.AreEqual(ReferenceHash(input), NameHash.Compute(input), input);
        }
    }

    [TestMethod]
    public void Compute_NameView_MatchesSpanForBothEncodings()
    {
        foreach (var input in HashInputs())
        {
            var wide = new NameView(MemoryMarshal.AsBytes(input.AsSpan()), isUtf16: true);
            Assert.AreEqual(NameHash.Compute(input), NameHash.Compute(wide), input);
            if (Ascii.IsValid(input))
            {
                var narrow = new NameView(Encoding.ASCII.GetBytes(input), isUtf16: false);
                Assert.AreEqual(NameHash.Compute(input), NameHash.Compute(narrow), input);
            }
        }
    }

    [TestMethod]
    public void Compute_PinsKnownConstants()
    {
        Assert.AreEqual(14695981039346656037UL, NameHash.Compute(""));
        Assert.AreEqual(650948300150757124UL, NameHash.Compute("a"));
        Assert.AreEqual(NameHash.Compute("README.MD"), NameHash.Compute("readme.md"));
    }

    [TestMethod]
    public void Compute_Span_MatchesReferenceForEveryUnitAndManyMixedNames()
    {
        for (var unit = 0; unit <= char.MaxValue; unit++)
        {
            var single = ((char)unit).ToString();
            Assert.AreEqual(ReferenceHash(single), NameHash.Compute(single), $"U+{unit:X4}");
        }

        foreach (var name in GeneratedNames())
        {
            Assert.AreEqual(ReferenceHash(name), NameHash.Compute(name), name);
            var wide = new NameView(MemoryMarshal.AsBytes(name.AsSpan()), isUtf16: true);
            Assert.AreEqual(ReferenceHash(name), NameHash.Compute(wide), name);
        }
    }

    [TestMethod]
    public void Compute_NarrowNameView_MatchesReferenceForEveryByte()
    {
        // Shared block storage is untrusted, so a narrow entry can hold bytes that fold above U+00FF.
        for (var value = 0; value <= byte.MaxValue; value++)
        {
            var narrow = new NameView(new[] { (byte)'a', (byte)value, (byte)'z' }, isUtf16: false);
            Assert.AreEqual(ReferenceHash($"a{(char)value}z"), NameHash.Compute(narrow), $"0x{value:X2}");
        }
    }

    static IEnumerable<string> GeneratedNames()
    {
        // ASCII, Latin-1, wider letters, CJK, and both halves of surrogate pairs, paired by chance or left unpaired.
        (int First, int Last)[] ranges =
        [
            (0x00, 0x7F), ('a', 'z'), (0x80, 0xFF), (0x100, 0x52F), (0x4E00, 0x4FFF), (0xD800, 0xD83F),
            (0xDC00, 0xDFFF)
        ];
        var random = new Random(1673);
        for (var count = 0; count < 20000; count++)
        {
            var characters = new char[random.Next(0, 40)];
            var asciiOnly = count % 2 == 0;
            for (var index = 0; index < characters.Length; index++)
            {
                var (first, last) = ranges[random.Next(asciiOnly ? 2 : ranges.Length)];
                characters[index] = (char)random.Next(first, last + 1);
            }

            yield return new string(characters);
        }
    }
}
