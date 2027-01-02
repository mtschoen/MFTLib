using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace MFTLib.Index;

/// <summary>
///     The first pass of a name query: resolves which interned entries match once, so the second pass over rows is a
///     membership test on the row's name identifier. An entry pass captures the published entry count, so a name a
///     live watch interns afterwards is outside this pass, while row contents stay live.
/// </summary>
sealed class NameQueryMatches : IDisposable
{
    internal const uint SingleThreadedNameThreshold = 32768;

    readonly uint _entryCount;
    readonly bool _usesBitset;
#if QUERY_TEST_INSTRUMENTATION
    readonly Action? _checkpointObserver;
#endif
    ulong[]? _matchingNames;
    NameIdCandidates _candidates;

    /// <summary>Builds the pass, observing cancellation at setup and every <see cref="QueryCancellation.Interval" /> entries.</summary>
    internal NameQueryMatches(BlockFile block, SearchQuery query, CancellationToken cancellationToken
#if QUERY_TEST_INSTRUMENTATION
        , Action? checkpointObserver = null
#endif
    )
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.NamePattern);
#if QUERY_TEST_INSTRUMENTATION
        _checkpointObserver = checkpointObserver;
#endif
        Checkpoint(cancellationToken);
        _entryCount = block.NameEntryCount;
        // Observed again once the count is fixed, before any chain is set up: the window in which a live writer can
        // publish a name this pass must ignore.
        Checkpoint(cancellationToken);
        var pattern = new NamePattern(query.NamePattern, query.MatchMode, query.CaseSensitive);
        try
        {
            if (query.MatchMode == NameMatchMode.Exact)
            {
                AddExactCandidates(block, pattern, query.CaseSensitive, cancellationToken);
                _candidates.Seal();
                return;
            }

            _usesBitset = true;
            _matchingNames = BuildBitset(block, pattern, cancellationToken);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Whether the pass resolved a set of exact-match identifiers, which postings can enumerate, rather than a bitset.</summary>
    internal bool IsExactCandidates => !_usesBitset;

    /// <summary>The published entry count this pass captured; identifiers above it are outside the pass.</summary>
    internal uint EntryCount => _entryCount;

    /// <summary>How many identifiers the exact pass matched.</summary>
    internal int CandidateCount => _candidates.Count;

    /// <summary>The <paramref name="index" />th matched identifier of an exact pass.</summary>
    internal uint CandidateAt(int index) => _candidates[index];

    /// <summary>Whether a bitset pass matched identifier zero, the unnamed rows, which the posting regions do not list.</summary>
    internal bool MatchesUnnamed => _matchingNames is { } bits && (bits[0] & 1) != 0;

    /// <summary>The match bitset, including identifier zero. Only a bitset pass (not <see cref="IsExactCandidates" />) has it.</summary>
    internal ReadOnlySpan<ulong> MatchingWords =>
        _matchingNames.AsSpan(0, checked((int)(((ulong)_entryCount + 64) / 64)));

    /// <summary>The nonzero identifiers a bitset pass matched, ascending. Only a bitset pass (not <see cref="IsExactCandidates" />) has them.</summary>
    internal uint[] MatchedIdentifiers()
    {
        var words = MatchingWords;
        var count = 0;
        foreach (var word in words)
        {
            count += BitOperations.PopCount(word);
        }

        var identifiers = new uint[count - (MatchesUnnamed ? 1 : 0)];
        var written = 0;
        for (var wordIndex = 0; wordIndex < words.Length; wordIndex++)
        {
            var word = wordIndex == 0 ? words[0] & ~1UL : words[wordIndex];
            while (word != 0)
            {
                identifiers[written++] = (uint)(wordIndex * 64 + BitOperations.TrailingZeroCount(word));
                word &= word - 1;
            }
        }

        return identifiers;
    }

    /// <summary>Whether some candidate spells the pattern exactly, ignoring the case setting.</summary>
    internal bool HasOrdinalMatch { get; private set; }

    /// <summary>The identifier of the entry that spells the pattern exactly; meaningful only with <see cref="HasOrdinalMatch" />.</summary>
    uint OrdinalMatchId { get; set; }

    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    internal bool Matches(in FileRow row)
    {
        var nameId = FileRow.DescriptorNameId(FileRow.ReadDescriptorWord(in row));
        if (_usesBitset)
        {
            // A watch can append names after this query's entry pass. They are outside this pass.
            return nameId <= _entryCount && _matchingNames is { } bits &&
                   (bits[(int)(nameId >> 6)] & (1UL << (int)(nameId & 63))) != 0;
        }

        // Like the bitset branch: a name interned after the entry pass is outside it.
        return nameId <= _entryCount && _candidates.Contains(nameId);
    }

    /// <summary>Whether the row carries the entry that spells the pattern exactly.</summary>
    [SuppressMessage("Roslynator", "RCS1242",
        Justification = "FileRow is explicit-layout and intentionally mutable for field-by-field disk mapping.")]
    internal bool IsOrdinalMatch(in FileRow row) =>
        HasOrdinalMatch && FileRow.DescriptorNameId(FileRow.ReadDescriptorWord(in row)) == OrdinalMatchId;

    void AddExactCandidates(BlockFile block, NamePattern pattern, bool caseSensitive,
        CancellationToken cancellationToken)
    {
        if (caseSensitive || pattern.Text.Length == 0)
        {
            if (NamePool.TryFindOrdinal(block, pattern.Text, cancellationToken, out var nameId
#if QUERY_TEST_INSTRUMENTATION
                    , _checkpointObserver
#endif
                ) &&
                nameId <= _entryCount)
            {
                _candidates.Add(nameId);
                HasOrdinalMatch = true;
                OrdinalMatchId = nameId;
            }

            return;
        }

        // Every casing of a name shares the folded hash, so one chain holds all of its spellings.
        var scratch = Array.Empty<char>();
        var walker = NamePool.WalkChain(block, NameHash.Compute(pattern.Text), cancellationToken
#if QUERY_TEST_INSTRUMENTATION
            , _checkpointObserver
#endif
        );
        while (walker.MoveNext(out var nameId, out var entry))
        {
            if (nameId > _entryCount)
            {
                continue;
            }

            var view = NamePool.ReadEntry(block, nameId, entry);
            if (!pattern.Matches(view, ref scratch))
            {
                continue;
            }

            _candidates.Add(nameId);
            if (!HasOrdinalMatch && view.EqualsOrdinal(pattern.Text))
            {
                HasOrdinalMatch = true;
                OrdinalMatchId = nameId;
            }
        }
    }

    ulong[] BuildBitset(BlockFile block, NamePattern pattern, CancellationToken cancellationToken)
    {
        var wordCount = checked((int)(((ulong)_entryCount + 64) / 64));
        var bits = ArrayPool<ulong>.Shared.Rent(wordCount);
        bits.AsSpan(0, wordCount).Clear();
        try
        {
            void ScanRange(uint start, uint end)
            {
                var scratch = Array.Empty<char>();
                for (var nameId = start; nameId < end; nameId++)
                {
                    if ((nameId - start) % QueryCancellation.Interval == 0 && nameId != start)
                    {
                        Checkpoint(cancellationToken);
                    }

                    var view = nameId == 0 ? default : NamePool.Read(block, nameId);
                    if (pattern.Matches(view, ref scratch))
                    {
                        bits[(int)(nameId >> 6)] |= 1UL << (int)(nameId & 63);
                    }
                }
            }

            var nameCount = _entryCount + 1;
            if (nameCount < SingleThreadedNameThreshold)
            {
                ScanRange(0, nameCount);
            }
            else
            {
                var partitions = ScanPartitioning.Partition((uint)wordCount, Environment.ProcessorCount);
                RowScanCore.RunParallel(partitions.Count, index =>
                {
                    var (startWord, endWord) = partitions[index];
                    ScanRange(startWord * 64, Math.Min(nameCount, endWord * 64));
                }, cancellationToken);
            }

            Checkpoint(cancellationToken);
            return bits;
        }
        catch
        {
            ArrayPool<ulong>.Shared.Return(bits);
            throw;
        }
    }

#if !QUERY_TEST_INSTRUMENTATION
    static
#endif
    void Checkpoint(CancellationToken cancellationToken)
    {
#if QUERY_TEST_INSTRUMENTATION
        _checkpointObserver?.Invoke();
#endif
        cancellationToken.ThrowIfCancellationRequested();
    }

    public void Dispose()
    {
        var matchingNames = Interlocked.Exchange(ref _matchingNames, null);
        if (matchingNames is not null)
        {
            ArrayPool<ulong>.Shared.Return(matchingNames);
        }

        _candidates.Dispose();
    }
}
