using System.Runtime.InteropServices;
using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.Search;

/// <summary>
/// Thread-safe in-memory BM25 inverted index.
/// Parameters: k1=1.5, b=0.75 (Lucene defaults).
/// </summary>
/// <remarks>
/// It keeps its own copy of each chunk's metadata, which keyword and ensemble hits carry. It
/// implements <see cref="IChunkMetadataWritable"/> and <see cref="IChunkMetadataCountable"/> so that
/// copy can be tagged and counted like the vector store's (#1166);
/// <c>ChunkMetadataTagger</c> writes both.
/// </remarks>
public sealed class InMemoryBm25Index : IBm25Index, IChunkMetadataWritable, IChunkMetadataCountable, IChunkMetadataSyncable
{
    private const double K1 = 1.5;
    private const double B = 0.75;

    private readonly Dictionary<string, List<(int docId, int tf)>> _postings = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (TextChunk chunk, int length)> _docs = [];

    /// <summary>
    /// Document id → the internal doc ids indexed under it. Exists so <see cref="Remove"/> can
    /// answer "is this document present at all?" in O(1) instead of scanning <see cref="_docs"/>
    /// and every postings list. That matters because <c>StorageBehavior</c> calls
    /// <see cref="Remove"/> before every ingest, including first-time ingests that have nothing
    /// to remove: without the early exit, bulk-ingesting N documents costs O(N²).
    /// </summary>
    private readonly Dictionary<string, List<int>> _docIdsByDocument = new(StringComparer.Ordinal);

    private readonly ReaderWriterLockSlim _lock = new();
    private readonly SynonymMap? _synonymMap;

    /// <summary>
    /// The next internal doc id to hand out. Owned by the index because only the index knows
    /// which ids are already taken.
    /// </summary>
    /// <remarks>
    /// <b>It used to be a counter on <c>PipelineIngestor</c>, and that was the bug (#490).</b>
    /// That counter started at 0 in every process, while a persisted index reloads the ids it
    /// already holds — so after a restart the allocator handed out ids the index had, <c>Add</c>
    /// saw a duplicate and returned, and the document was silently missing from keyword and hybrid
    /// search. Measured: alpha=1 hit, bravo=0 hits across one restart. It also left both rebuilders
    /// unable to write BM25 at all (#487), because they had no counter to borrow and stubbed it as
    /// <c>() =&gt; 0</c>.
    /// </remarks>
    private int _nextDocId;

    public InMemoryBm25Index(SynonymMap? synonymMap = null)
    {
        _synonymMap = synonymMap;
    }

    /// <inheritdoc/>
    public int Add(TextChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);

        int docId;
        _lock.EnterWriteLock();
        try
        {
            docId = _nextDocId++;
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        AddCore(docId, chunk);
        return docId;
    }

    /// <summary>
    /// Indexes a chunk under an id the caller already owns.
    /// </summary>
    /// <remarks>
    /// Internal, and it exists for exactly one caller: <c>SqliteBm25Index</c> reloading the ids it
    /// persisted. Every other path allocates through <see cref="Add(TextChunk)"/>, because an id
    /// nobody can pass is an id nobody can collide.
    /// </remarks>
    internal void AddWithId(int docId, TextChunk chunk)
    {
        _lock.EnterWriteLock();
        try
        {
            if (docId >= _nextDocId)
                _nextDocId = docId + 1;
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        AddCore(docId, chunk);
    }

    private void AddCore(int docId, TextChunk chunk)
    {
        var tokens = Tokenize(chunk.Text, _synonymMap);
        var tf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ref readonly var token in CollectionsMarshal.AsSpan(tokens))
            tf[token] = tf.TryGetValue(token, out var count) ? count + 1 : 1;

        _lock.EnterWriteLock();
        try
        {
            if (_docs.ContainsKey(docId))
            {
                // Unreachable through Add, which allocates, and through AddWithId, whose only
                // caller replays a primary key. It USED to be a silent return, and that is what
                // turned #490 from a collision into missing data: a document ingested after a
                // restart was dropped here with nothing to observe it by. If a future caller
                // reintroduces a collision it should find out immediately.
                throw new InvalidOperationException(
                    $"BM25 internal doc id {docId} is already indexed. Ids are assigned by the " +
                    "index itself, so a duplicate means a caller supplied one -- remove the " +
                    "document before re-adding it.");
            }
            _docs[docId] = (chunk, tokens.Count);

            var documentId = chunk.DocumentId.Value;
            if (!_docIdsByDocument.TryGetValue(documentId, out var docIds))
            {
                docIds = [];
                _docIdsByDocument[documentId] = docIds;
            }
            docIds.Add(docId);

            foreach (var (term, freq) in tf)
            {
                if (!_postings.TryGetValue(term, out var list))
                {
                    list = [];
                    _postings[term] = list;
                }
                list.Add((docId, freq));
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Removes every chunk indexed under <paramref name="documentId"/>. Absent documents cost
    /// a single dictionary lookup — see <see cref="_docIdsByDocument"/> for why that early exit
    /// is load-bearing rather than a micro-optimisation.
    /// </summary>
    public void Remove(string documentId)
    {
        _lock.EnterWriteLock();
        try
        {
            if (!_docIdsByDocument.TryGetValue(documentId, out var toRemove))
                return;

            _docIdsByDocument.Remove(documentId);

            foreach (ref readonly var docId in CollectionsMarshal.AsSpan(toRemove))
                _docs.Remove(docId);

            var toRemoveSet = new HashSet<int>(toRemove);
            foreach (var list in _postings.Values)
                list.RemoveAll(entry => toRemoveSet.Contains(entry.docId));

            var emptyTerms = new List<string>();
            foreach (var kv in _postings)
            {
                if (kv.Value.Count == 0)
                    emptyTerms.Add(kv.Key);
            }

            foreach (ref readonly var term in CollectionsMarshal.AsSpan(emptyTerms))
                _postings.Remove(term);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<(TextChunk chunk, double score)> Search(
        string query, int topK, IDictionary<string, MetadataValue>? metadataFilter = null)
    {
        var queryTokens = Tokenize(query, _synonymMap);
        if (queryTokens.Count == 0) return [];
        if (topK <= 0) return [];

        // Deduplicate query tokens before acquiring lock to avoid LINQ inside loop
        var uniqueTokens = new HashSet<string>(queryTokens, StringComparer.Ordinal);

        _lock.EnterReadLock();
        try
        {
            if (_docs.Count == 0) return [];

            double totalLength = 0;
            foreach (var d in _docs.Values)
                totalLength += d.length;
            var avgDocLen = totalLength / _docs.Count;
            var docCount = _docs.Count;
            var scores = new Dictionary<int, double>();

            foreach (var token in uniqueTokens)
            {
                if (!_postings.TryGetValue(token, out var postingList)) continue;

                var df = postingList.Count;
                var idf = Math.Log((docCount - df + 0.5) / (df + 0.5) + 1.0);

                foreach (var (docId, tf) in CollectionsMarshal.AsSpan(postingList))
                {
                    var docLen = _docs[docId].length;
                    var tfNorm = (tf * (K1 + 1)) / (tf + K1 * (1 - B + B * docLen / avgDocLen));
                    scores[docId] = scores.TryGetValue(docId, out var s) ? s + idf * tfNorm : idf * tfNorm;
                }
            }

            var result = new List<(TextChunk chunk, double score)>(Math.Min(scores.Count, topK));
            foreach (var kv in scores)
            {
                var chunk = _docs[kv.Key].chunk;

                // Filtered before the sort and the topK truncation below, which is the whole
                // advantage of filtering here rather than in the caller: topK comes back full of
                // eligible chunks instead of the best overall with the ineligible ones removed.
                if (!MetadataFilterMatcher.Matches(chunk, metadataFilter))
                    continue;

                result.Add((chunk, kv.Value));
            }

            result.Sort(static (a, b) => b.score.CompareTo(a.score));

            if (result.Count > topK)
                result.RemoveRange(topK, result.Count - topK);

            return result;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <inheritdoc />
    public Task<long> CountChunksMissingKeyAsync(
        string key, IDictionary<string, MetadataValue>? filter, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        long count = 0;
        _lock.EnterReadLock();
        try
        {
            foreach (var (chunk, _) in _docs.Values)
            {
                if (!chunk.Metadata.ContainsKey(key) && MetadataFilterMatcher.Matches(chunk, filter))
                    count++;
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        return Task.FromResult(count);
    }

    /// <inheritdoc />
    public Task<long> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        long count = 0;
        _lock.EnterReadLock();
        try
        {
            foreach (var (chunk, _) in _docs.Values)
            {
                if (WouldChange(chunk, key, value, filter, overwrite))
                    count++;
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        return Task.FromResult(count);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Runs under the write lock, so a search sees every chunk before or after the write, never a
    /// mix. A changed chunk is replaced by a copy with a new metadata dictionary: the chunk the
    /// caller indexed is never mutated. The postings stay as they are, since the text does not
    /// change.
    /// </remarks>
    public Task<long> SetChunkMetadataAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterWriteLock();
        try
        {
            var changed = new List<int>();
            foreach (var (docId, (chunk, _)) in _docs)
            {
                if (WouldChange(chunk, key, value, filter, overwrite))
                    changed.Add(docId);
            }

            foreach (var docId in changed)
            {
                var (chunk, length) = _docs[docId];
                _docs[docId] = (chunk with { Metadata = WithEntry(chunk.Metadata, key, value) }, length);
            }

            return Task.FromResult((long)changed.Count);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<(ChunkKey Key, MetadataValue? Value)>> GetChunkMetadataValuesAsync(
        string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterReadLock();
        try
        {
            var values = new List<(ChunkKey Key, MetadataValue? Value)>(_docs.Count);
            foreach (var (chunk, _) in _docs.Values)
            {
                values.Add((
                    new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex),
                    chunk.Metadata.TryGetValue(key, out var value) ? value : (MetadataValue?)null));
            }

            return Task.FromResult<IReadOnlyList<(ChunkKey Key, MetadataValue? Value)>>(values);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <inheritdoc />
    /// <remarks>Runs under the write lock, like <see cref="SetChunkMetadataAsync"/>.</remarks>
    public Task<long> SetChunkMetadataValuesAsync(
        string key, IReadOnlyDictionary<ChunkKey, MetadataValue?> values, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(values);
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterWriteLock();
        try
        {
            var changed = new List<(int DocId, IDictionary<string, MetadataValue> Metadata)>();
            foreach (var (docId, (chunk, _)) in _docs)
            {
                if (values.TryGetValue(new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex), out var value)
                    && WithValue(chunk.Metadata, key, value is null, value.GetValueOrDefault()) is { } metadata)
                {
                    changed.Add((docId, metadata));
                }
            }

            foreach (var (docId, metadata) in changed)
            {
                var (chunk, length) = _docs[docId];
                _docs[docId] = (chunk with { Metadata = metadata }, length);
            }

            return Task.FromResult((long)changed.Count);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Replaces the metadata of the chunks under the given internal ids, skipping an id no longer
    /// indexed.
    /// </summary>
    /// <remarks>
    /// Internal, for <c>SqliteBm25Index</c>: it decides which rows change inside its own
    /// transaction, then brings this copy in line with what it committed.
    /// </remarks>
    internal void ReplaceMetadata(IReadOnlyList<(int DocId, IDictionary<string, MetadataValue> Metadata)> changes)
    {
        _lock.EnterWriteLock();
        try
        {
            foreach (var (docId, metadata) in changes)
            {
                if (_docs.TryGetValue(docId, out var entry))
                    _docs[docId] = (entry.chunk with { Metadata = metadata }, entry.length);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Whether setting <paramref name="key"/> to <paramref name="value"/> changes
    /// <paramref name="chunk"/>: it matches the filter and lacks the key, or, with
    /// <paramref name="overwrite"/>, holds a different value. The semantics
    /// <see cref="IChunkMetadataWritable"/> states, shared with <c>SqliteBm25Index</c>.
    /// </summary>
    internal static bool WouldChange(
        TextChunk chunk,
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite) =>
        (!chunk.Metadata.TryGetValue(key, out var existing) || (overwrite && existing != value))
        && MetadataFilterMatcher.Matches(chunk, filter);

    /// <summary>
    /// Returns a copy of <paramref name="metadata"/> with <paramref name="key"/> set to
    /// <paramref name="value"/>, or removed when <paramref name="remove"/> is set; or
    /// <see langword="null"/> when that changes nothing.
    /// </summary>
    internal static Dictionary<string, MetadataValue>? WithValue(
        IDictionary<string, MetadataValue> metadata, string key, bool remove, MetadataValue value)
    {
        var has = metadata.TryGetValue(key, out var existing);
        if (!remove)
            return has && existing == value ? null : WithEntry(metadata, key, value);

        if (!has)
            return null;

        var removed = new Dictionary<string, MetadataValue>(metadata, StringComparer.Ordinal);
        removed.Remove(key);
        return removed;
    }

    /// <summary>Returns a copy of <paramref name="metadata"/> with <paramref name="key"/> set.</summary>
    internal static Dictionary<string, MetadataValue> WithEntry(
        IDictionary<string, MetadataValue> metadata, string key, MetadataValue value) =>
        new(metadata, StringComparer.Ordinal) { [key] = value };

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _lock.EnterWriteLock();
        try
        {
            _docs.Clear();
            _postings.Clear();
            _docIdsByDocument.Clear();
        }
        finally
        {
            _lock.ExitWriteLock();
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Dispose() => _lock.Dispose();

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    internal static List<string> Tokenize(string text, SynonymMap? synonymMap = null)
    {
        var baseTokens = ExtractBaseTokens(text);

        if (synonymMap is null) return baseTokens;

        // Pass 2: expand single base tokens.
        var tokens = new List<string>(baseTokens);
        foreach (ref readonly var token in CollectionsMarshal.AsSpan(baseTokens))
            foreach (var syn in synonymMap.Expand(token))
                tokens.AddRange(Tokenize(syn));

        // Pass 3: expand multi-word phrases formed by consecutive *base* tokens only.
        // The inner window is capped at MaxKeyTokenCount so the scan is
        // O(n * maxPhraseLen) rather than O(n²). When all keys are single-word
        // (MaxKeyTokenCount <= 1) this pass is skipped entirely.
        var maxPhraseLen = synonymMap.MaxKeyTokenCount;
        if (baseTokens.Count > 1 && maxPhraseLen > 1)
        {
            for (int i = 0; i < baseTokens.Count; i++)
                for (int len = 2; len <= maxPhraseLen && i + len <= baseTokens.Count; len++)
                {
                    var phrase = string.Join(" ", baseTokens.GetRange(i, len));
                    foreach (var syn in synonymMap.Expand(phrase))
                        tokens.AddRange(Tokenize(syn));
                }
        }

        return tokens;
    }

    /// <summary>
    /// Splits text into the terms BM25 counts: whitespace-delimited words, and character bigrams
    /// for scripts that do not delimit words.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The word rule alone made this index inert for CJK (#299).</b> Splitting on runs of
    /// <see cref="char.IsLetterOrDigit(char)"/> is Unicode-aware and works for every script that
    /// puts spaces between words — Latin, Cyrillic, Greek, Arabic, Hebrew. Chinese, Japanese and
    /// Korean do not, so an entire sentence became ONE token:
    /// </para>
    /// <code>
    ///   "the quick brown fox"   -> 4 tokens
    ///   "人工智能是未来"          -> 1 token, the whole sentence
    /// </code>
    /// <para>
    /// One token per sentence makes term frequency meaningless: nothing matches short of an exact
    /// sentence repeat, so hybrid retrieval silently degraded to dense-only for those languages
    /// without erroring.
    /// </para>
    /// <para>
    /// <b>Overlapping bigrams, which is what Lucene's CJK analyzer does.</b> <c>人工智能</c> becomes
    /// <c>人工 工智 智能</c>. It needs no dictionary and no segmentation model — the cost is one
    /// extra term per character and some imprecision at word boundaries, against an index that
    /// previously matched nothing at all. A dictionary segmenter is better and is what the tokeniser
    /// seam in #299 would let someone plug in.
    /// </para>
    /// <para>
    /// <b>Nothing changes for text without CJK.</b> The ranges below appear in no Latin, Cyrillic,
    /// Greek, Arabic or Hebrew text, so every existing corpus tokenises exactly as before — which is
    /// why this is a default rather than an option.
    /// </para>
    /// </remarks>
    /// <param name="text">The text to split.</param>
    /// <returns>The terms, lower-cased.</returns>
    private static List<string> ExtractBaseTokens(string text)
    {
        var baseTokens = new List<string>();
        var lower = text.ToLowerInvariant();
        var start = -1;

        for (int i = 0; i <= lower.Length; i++)
        {
            var isCjk = i < lower.Length && IsCjk(lower[i]);
            var isAlnum = !isCjk && i < lower.Length && char.IsLetterOrDigit(lower[i]);

            if (isAlnum && start == -1)
            {
                start = i;
            }
            else if (!isAlnum && start != -1)
            {
                baseTokens.Add(lower[start..i]);
                start = -1;
            }

            // A CJK run ends the word token before it and contributes bigrams of its own.
            if (isCjk)
            {
                var runEnd = i;
                while (runEnd < lower.Length && IsCjk(lower[runEnd]))
                {
                    runEnd++;
                }

                AddCjkBigrams(baseTokens, lower.AsSpan(i, runEnd - i));
                i = runEnd - 1;
            }
        }

        return baseTokens;
    }

    /// <summary>Adds overlapping character bigrams, or the single character when the run is one.</summary>
    /// <param name="tokens">Receives the terms.</param>
    /// <param name="run">A run of CJK characters.</param>
    private static void AddCjkBigrams(List<string> tokens, ReadOnlySpan<char> run)
    {
        // A lone character still has to be searchable — a one-character run yields itself rather
        // than nothing, which is the edge case a naive bigram loop drops.
        if (run.Length == 1)
        {
            tokens.Add(run.ToString());
            return;
        }

        for (var i = 0; i + 1 < run.Length; i++)
        {
            tokens.Add(run.Slice(i, 2).ToString());
        }
    }

    /// <summary>Reports whether a character belongs to a script that does not delimit words.</summary>
    /// <remarks>
    /// CJK ideographs and their extension A, the compatibility block, Hiragana, Katakana, and Hangul
    /// syllables and Jamo. Deliberately does not include Thai, Khmer or Lao: those are also
    /// undelimited but bigramming them is not the accepted treatment, and claiming support this
    /// change has not tested would be worse than leaving them as they are.
    /// </remarks>
    /// <param name="c">The character to classify.</param>
    /// <returns>Whether the character is CJK.</returns>
    private static bool IsCjk(char c) =>
        (c >= '一' && c <= '鿿') ||     // CJK Unified Ideographs
        (c >= '㐀' && c <= '䶿') ||     // CJK Unified Ideographs Extension A
        (c >= '豈' && c <= '﫿') ||     // CJK Compatibility Ideographs
        (c >= '぀' && c <= 'ゟ') ||     // Hiragana
        (c >= '゠' && c <= 'ヿ') ||     // Katakana
        (c >= '가' && c <= '힯') ||     // Hangul Syllables
        (c >= 'ᄀ' && c <= 'ᇿ');       // Hangul Jamo
}
