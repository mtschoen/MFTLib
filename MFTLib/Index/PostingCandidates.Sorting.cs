using System.Buffers;
using System.Numerics;

namespace MFTLib.Index;

/// <summary>Puts gathered candidates in ascending row order, each row once.</summary>
sealed partial class PostingCandidates
{
    void SortAndDeduplicate()
    {
        var span = _rows.AsSpan(0, _count);
        var wordCount = (int)(((ulong)RowCount + LinkRowCount) / 64) + 1;
        if ((long)_count * BitmapSortDivisor >= wordCount)
        {
            SortThroughRowBitmap(span, wordCount);
            return;
        }

        span.Sort();
        var kept = 0;
        for (var index = 0; index < span.Length; index++)
        {
            if (index == 0 || span[index] != span[index - 1])
            {
                span[kept++] = span[index];
            }
        }

        _count = kept;
    }

    /// <summary>
    ///     Sorts and de-duplicates by marking each row in a bitmap of the captured rows and reading the marks back in
    ///     order: linear in the rows and the candidates, where a comparison sort of a large candidate set is not. The link
    ///     rows' bits follow the record rows' without a gap. A row the pass does not cover is dropped here, as
    ///     verification would skip it.
    /// </summary>
    void SortThroughRowBitmap(Span<uint> span, int wordCount)
    {
        var bitmap = ArrayPool<ulong>.Shared.Rent(wordCount);
        try
        {
            var words = bitmap.AsSpan(0, wordCount);
            words.Clear();
            foreach (var row in span)
            {
                if (Covers(row))
                {
                    var position = row < RowCount ? row : row - LinkLayout.FirstRowIndex + RowCount;
                    words[(int)(position >> 6)] |= 1UL << (int)(position & 63);
                }
            }

            var kept = 0;
            for (var wordIndex = 0; wordIndex < words.Length; wordIndex++)
            {
                var word = words[wordIndex];
                while (word != 0)
                {
                    var position = (uint)wordIndex * 64 + (uint)BitOperations.TrailingZeroCount(word);
                    span[kept++] = position < RowCount ? position : position - RowCount + LinkLayout.FirstRowIndex;
                    word &= word - 1;
                }
            }

            _count = kept;
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(bitmap);
        }
    }
}
