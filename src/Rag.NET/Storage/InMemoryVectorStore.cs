using System.Runtime.InteropServices;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.PostRetrieval;

namespace Rag.NET.Storage;

/// <summary>
/// Thread-safe in-memory <see cref="IVectorStore"/> with learned sparse-vector support
/// (<see cref="ISparseSearchable"/>). Dense search scores by cosine similarity over a linear
/// scan; sparse search scores by dot product over an inverted postings index
/// (<c>term id → (slot, weight)</c>, mirroring <c>InMemoryBm25Index</c>).
/// Both sides are keyed by <c>(DocumentId, ChunkIndex)</c>: re-storing a chunk replaces its
/// vectors instead of duplicating them.
/// Intended for tests, samples, and small corpora — nothing is persisted.
/// </summary>
public sealed class InMemoryVectorStore : IVectorStore, ISparseSearchable, IChunkLookup, IChunkEmbeddingLookup, IChunkMetadataCountable, IChunkMetadataWritable, IDisposable
{
    private readonly ReaderWriterLockSlim _lock = new();

    // Dense side: (docId, chunkIndex) → chunk + embedding + its norm, computed once on write.
    private readonly Dictionary<(string DocId, int ChunkIndex), DenseEntry> _dense = [];

    // Sparse side: slot registry + inverted postings (InMemoryBm25Index structure).
    private readonly Dictionary<(string DocId, int ChunkIndex), int> _sparseSlots = [];
    private readonly Dictionary<int, (EmbeddedChunk Chunk, SparseVector Sparse)> _slotEntries = [];
    private readonly Dictionary<int, List<(int Slot, float Weight)>> _postings = [];
    private int _nextSlot;

    /// <inheritdoc />
    public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterWriteLock();
        try
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                var chunk = chunks[i];
                _dense[(chunk.Chunk.DocumentId.Value, chunk.Chunk.ChunkIndex)] =
                    new DenseEntry(chunk, EmbeddingMath.Norm(chunk.Embedding.Span));
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.TopK <= 0)
            return Task.FromResult<IReadOnlyList<SearchResult>>([]);

        _lock.EnterReadLock();
        try
        {
            // Capacity is bounded by the corpus as well as by TopK: a caller asking for more
            // results than exist must not size an array to the request, which is what the
            // corpus-sized list it replaced did implicitly.
            var top = new TopScores(Math.Min(options.TopK, _dense.Count));

            // The query's norm is fixed for the whole scan, and each entry's was computed on
            // write, so the per-candidate work is one dot product rather than three.
            var query = queryEmbedding.Span;
            var queryNorm = EmbeddingMath.Norm(query);

            foreach (var entry in _dense.Values)
            {
                if (!MetadataFilterMatcher.Matches(entry.Embedded.Chunk, options.MetadataFilter))
                    continue;

                // An entry of another width cannot be compared with the query. Scoring it 0 let it
                // through under the default MinScore of 0, so it is skipped instead (#1114).
                if (entry.Embedded.Embedding.Length != query.Length)
                    continue;

                double score = EmbeddingMath.CosineSimilarity(
                    query, queryNorm, entry.Embedded.Embedding.Span, entry.Norm);
                if (score < options.MinScore)
                    continue;

                top.Add(score, entry.Embedded);
            }

            return Task.FromResult(top.ToResults());
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <inheritdoc />
    public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        return DeleteRangeAsync(documentId, int.MinValue, int.MaxValue, cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteFromChunkIndex => true;

    /// <inheritdoc />
    public Task DeleteByDocumentIdAsync(
        string documentId, int fromChunkIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        return DeleteRangeAsync(documentId, fromChunkIndex, int.MaxValue, cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteChunkIndexRange => true;

    /// <inheritdoc />
    public Task DeleteByDocumentIdAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fromChunkIndex, toChunkIndex);
        return DeleteRangeAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteSparseVectors => true;

    /// <inheritdoc />
    public Task DeleteSparseVectorsAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fromChunkIndex, toChunkIndex);
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterWriteLock();
        try
        {
            RemoveSparseRange(documentId, fromChunkIndex, toChunkIndex);
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    private Task DeleteRangeAsync(string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterWriteLock();
        try
        {
            RemoveKeysForDocument(_dense, documentId, fromChunkIndex, toChunkIndex);
            RemoveSparseRange(documentId, fromChunkIndex, toChunkIndex);
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    // Callers hold the write lock.
    private void RemoveSparseRange(string documentId, int fromChunkIndex, int toChunkIndex)
    {
        var sparseKeys = new List<(string DocId, int ChunkIndex)>();
        foreach (var key in _sparseSlots.Keys)
        {
            if (IsInRange(key, documentId, fromChunkIndex, toChunkIndex))
                sparseKeys.Add(key);
        }

        foreach (ref readonly var key in CollectionsMarshal.AsSpan(sparseKeys))
        {
            var slot = _sparseSlots[key];
            RemoveSlotPostings(slot);
            _slotEntries.Remove(slot);
            _sparseSlots.Remove(key);
        }
    }

    private static bool IsInRange((string DocId, int ChunkIndex) key, string documentId, int fromChunkIndex, int toChunkIndex) =>
        key.ChunkIndex >= fromChunkIndex && key.ChunkIndex <= toChunkIndex && string.Equals(key.DocId, documentId, StringComparison.Ordinal);

    /// <inheritdoc />
    /// <remarks>
    /// A dictionary lookup per key against the same <c>(DocumentId, ChunkIndex)</c> map dense
    /// search reads, under the read lock — so a concurrent store cannot be observed half-applied.
    /// </remarks>
    public Task<IReadOnlyList<TextChunk>> GetChunksAsync(
        IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();

        var found = new List<TextChunk>(keys.Count);

        _lock.EnterReadLock();
        try
        {
            for (var i = 0; i < keys.Count; i++)
            {
                var identity = (keys[i].DocumentId, keys[i].ChunkIndex);
                if (_dense.TryGetValue(identity, out var entry))
                {
                    found.Add(entry.Embedded.Chunk);
                }
                else if (_sparseSlots.TryGetValue(identity, out var slot))
                {
                    // A chunk stored only through StoreSparseAsync is still a stored chunk: sparse
                    // search returns it, and SetChunkMetadataAsync changes it.
                    found.Add(_slotEntries[slot].Chunk.Chunk);
                }
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        return Task.FromResult<IReadOnlyList<TextChunk>>(found);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A chunk stored only through <see cref="StoreSparseAsync"/> is absent, unlike in
    /// <see cref="GetChunksAsync"/>: it has no entry in the dense index.
    /// </remarks>
    public Task<IReadOnlyList<EmbeddedChunk>> GetEmbeddedChunksAsync(
        IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        cancellationToken.ThrowIfCancellationRequested();

        var found = new List<EmbeddedChunk>(keys.Count);

        _lock.EnterReadLock();
        try
        {
            for (var i = 0; i < keys.Count; i++)
            {
                if (_dense.TryGetValue((keys[i].DocumentId, keys[i].ChunkIndex), out var entry))
                    found.Add(entry.Embedded);
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        return Task.FromResult<IReadOnlyList<EmbeddedChunk>>(found);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Counts every chunk either search can return, by identity: a chunk stored both ways counts
    /// once, when either of its copies lacks the key and matches the filter.
    /// </remarks>
    public Task<long> CountChunksMissingKeyAsync(
        string key, IDictionary<string, MetadataValue>? filter, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        long count = 0;
        _lock.EnterReadLock();
        try
        {
            // An identity stored both ways counts once, when either copy qualifies: the two copies
            // can carry different metadata, and either search can return its own.
            foreach (var (identity, entry) in _dense)
            {
                if (IsMissingKey(entry.Embedded.Chunk, key, filter)
                    || (_sparseSlots.TryGetValue(identity, out var slot)
                        && IsMissingKey(_slotEntries[slot].Chunk.Chunk, key, filter)))
                {
                    count++;
                }
            }

            foreach (var (identity, slot) in _sparseSlots)
            {
                if (!_dense.ContainsKey(identity) && IsMissingKey(_slotEntries[slot].Chunk.Chunk, key, filter))
                    count++;
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        return Task.FromResult(count);
    }

    private static bool IsMissingKey(TextChunk chunk, string key, IDictionary<string, MetadataValue>? filter) =>
        !chunk.Metadata.ContainsKey(key) && MetadataFilterMatcher.Matches(chunk, filter);

    /// <inheritdoc />
    /// <remarks>
    /// Counts by identity, like <see cref="CountChunksMissingKeyAsync"/>: a chunk stored both ways
    /// counts once, when either of its copies would change.
    /// </remarks>
    public Task<long> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterReadLock();
        try
        {
            return Task.FromResult(ApplyMetadata(key, value, filter, overwrite, write: false));
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Updates both the dense and the sparse copy of a chunk, and counts an identity once. A
    /// changed copy is a new chunk with a new metadata dictionary: the chunk the caller stored is
    /// never mutated.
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
            return Task.FromResult(ApplyMetadata(key, value, filter, overwrite, write: true));
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    // Walks every identity once. With write false it only counts, under the read lock; with write
    // true it replaces each copy that changes, under the write lock.
    private long ApplyMetadata(
        string key, MetadataValue value, IDictionary<string, MetadataValue>? filter, bool overwrite, bool write)
    {
        var identities = new HashSet<(string DocId, int ChunkIndex)>(_dense.Keys);
        identities.UnionWith(_sparseSlots.Keys);

        long changed = 0;
        foreach (var identity in identities)
        {
            var identityChanged = false;

            if (_dense.TryGetValue(identity, out var entry) && WouldChange(entry.Embedded.Chunk, key, value, filter, overwrite))
            {
                identityChanged = true;
                if (write)
                    _dense[identity] = entry with { Embedded = WithMetadata(entry.Embedded, key, value) };
            }

            if (_sparseSlots.TryGetValue(identity, out var slot)
                && WouldChange(_slotEntries[slot].Chunk.Chunk, key, value, filter, overwrite))
            {
                identityChanged = true;
                if (write)
                {
                    var (chunk, sparse) = _slotEntries[slot];
                    _slotEntries[slot] = (WithMetadata(chunk, key, value), sparse);
                }
            }

            if (identityChanged)
                changed++;
        }

        return changed;
    }

    private static bool WouldChange(
        TextChunk chunk, string key, MetadataValue value, IDictionary<string, MetadataValue>? filter, bool overwrite) =>
        (chunk.Metadata.TryGetValue(key, out var existing) ? overwrite && existing != value : true)
        && MetadataFilterMatcher.Matches(chunk, filter);

    private static EmbeddedChunk WithMetadata(EmbeddedChunk embedded, string key, MetadataValue value)
    {
        var metadata = new Dictionary<string, MetadataValue>(embedded.Chunk.Metadata, StringComparer.Ordinal)
        {
            [key] = value,
        };
        return embedded with { Chunk = embedded.Chunk with { Metadata = metadata } };
    }

    /// <inheritdoc />
    public Task StoreSparseAsync(
        IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        cancellationToken.ThrowIfCancellationRequested();

        _lock.EnterWriteLock();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var (chunk, sparse) = items[i];
                if (sparse.Count == 0)
                    continue; // empty vector == no terms — nothing to index

                var key = (chunk.Chunk.DocumentId.Value, chunk.Chunk.ChunkIndex);
                if (_sparseSlots.TryGetValue(key, out var slot))
                {
                    RemoveSlotPostings(slot); // replace, don't duplicate
                }
                else
                {
                    slot = _nextSlot++;
                    _sparseSlots[key] = slot;
                }

                _slotEntries[slot] = (chunk, sparse);
                AddSlotPostings(slot, sparse);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
        SparseVector query,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (query.Count == 0 || options.TopK <= 0)
            return Task.FromResult<IReadOnlyList<SearchResult>>([]);

        _lock.EnterReadLock();
        try
        {
            var scores = AccumulateSparseScores(query);

            var scored = new List<(double Score, EmbeddedChunk Entry)>(scores.Count);
            foreach (var (slot, score) in scores)
            {
                if (score < options.MinScore)
                    continue;

                var entry = _slotEntries[slot];
                if (!MetadataFilterMatcher.Matches(entry.Chunk.Chunk, options.MetadataFilter))
                    continue;

                scored.Add((score, entry.Chunk));
            }

            return Task.FromResult(TakeTop(scored, options.TopK));
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public void Dispose() => _lock.Dispose();

    /// <summary>Dot product of the query against every slot sharing at least one term.</summary>
    private Dictionary<int, double> AccumulateSparseScores(SparseVector query)
    {
        var scores = new Dictionary<int, double>();
        var queryIndices = query.Indices.Span;
        var queryValues = query.Values.Span;
        for (var t = 0; t < queryIndices.Length; t++)
        {
            if (!_postings.TryGetValue(queryIndices[t], out var postingList))
                continue;

            var queryWeight = (double)queryValues[t];
            foreach (var (slot, weight) in CollectionsMarshal.AsSpan(postingList))
            {
                var contribution = queryWeight * weight;
                scores[slot] = scores.TryGetValue(slot, out var s) ? s + contribution : contribution;
            }
        }

        return scores;
    }

    private void AddSlotPostings(int slot, SparseVector sparse)
    {
        var indices = sparse.Indices.Span;
        var values = sparse.Values.Span;
        for (var t = 0; t < indices.Length; t++)
        {
            if (!_postings.TryGetValue(indices[t], out var list))
            {
                list = [];
                _postings[indices[t]] = list;
            }

            list.Add((slot, values[t]));
        }
    }

    /// <summary>Removes every posting for <paramref name="slot"/>, pruning emptied term lists.</summary>
    private void RemoveSlotPostings(int slot)
    {
        foreach (ref readonly var termId in _slotEntries[slot].Sparse.Indices.Span)
        {
            if (!_postings.TryGetValue(termId, out var list))
                continue;

            list.RemoveAll(entry => entry.Slot == slot);
            if (list.Count == 0)
                _postings.Remove(termId);
        }
    }

    private static void RemoveKeysForDocument(
        Dictionary<(string DocId, int ChunkIndex), DenseEntry> map, string documentId, int fromChunkIndex, int toChunkIndex)
    {
        var toRemove = new List<(string DocId, int ChunkIndex)>();
        foreach (var key in map.Keys)
        {
            if (IsInRange(key, documentId, fromChunkIndex, toChunkIndex))
                toRemove.Add(key);
        }

        foreach (ref readonly var key in CollectionsMarshal.AsSpan(toRemove))
            map.Remove(key);
    }

    /// <summary>
    /// The best <c>topK</c> entries seen so far, kept ordered by descending score.
    /// <para>
    /// <b>What it replaced, and why.</b> The dense scan used to collect every scoring entry into a
    /// <c>List</c> pre-sized to the whole corpus and then sort it to take ten. That allocated the
    /// corpus on every query — measured at <b>901 KB per query</b> over FiQA's 57,638 documents,
    /// large enough to land on the Large Object Heap, with Gen2 collections visible in the
    /// benchmark from 8,674 documents up — and paid O(n log n) to answer an O(n log k) question.
    /// Here k is the metric cutoff, ten or eleven, so the working set is two small arrays that
    /// live on the stack's side of the allocator and never grow with the corpus.
    /// </para>
    /// <para>
    /// Ties keep insertion order — the shift stops at the first strictly-lower score — where the
    /// previous unstable <c>List.Sort</c> left them arbitrary. That is a tightening, not a
    /// loosening, and the dense path's consumers re-sort with their own ordinal tie-break anyway.
    /// </para>
    /// </summary>
    /// <summary>A stored chunk with its norm, so the scan never recomputes what cannot change.</summary>
    /// <param name="Embedded">The chunk and its embedding, as stored.</param>
    /// <param name="Norm">The embedding's Euclidean norm, computed once on write.</param>
    private readonly record struct DenseEntry(EmbeddedChunk Embedded, float Norm);

    private struct TopScores
    {
        private readonly double[] _scores;
        private readonly EmbeddedChunk[] _entries;
        private int _count;

        public TopScores(int capacity)
        {
            _scores = new double[capacity];
            _entries = new EmbeddedChunk[capacity];
            _count = 0;
        }

        /// <summary>Offers an entry, keeping it only if it beats the current k-th best.</summary>
        public void Add(double score, EmbeddedChunk entry)
        {
            var full = _count == _scores.Length;
            if (full && score <= _scores[_count - 1])
                return;

            var position = full ? _count - 1 : _count++;
            while (position > 0 && _scores[position - 1] < score)
            {
                _scores[position] = _scores[position - 1];
                _entries[position] = _entries[position - 1];
                position--;
            }

            _scores[position] = score;
            _entries[position] = entry;
        }

        /// <summary>The kept entries as results, best first.</summary>
        public readonly IReadOnlyList<SearchResult> ToResults()
        {
            var results = new List<SearchResult>(_count);
            for (var i = 0; i < _count; i++)
                results.Add(new SearchResult { Chunk = _entries[i].Chunk, Score = _scores[i] });

            return results;
        }
    }

    private static IReadOnlyList<SearchResult> TakeTop(
        List<(double Score, EmbeddedChunk Entry)> scored, int topK)
    {
        scored.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        var count = Math.Min(topK, scored.Count);
        var results = new List<SearchResult>(count);
        for (var i = 0; i < count; i++)
            results.Add(new SearchResult { Chunk = scored[i].Entry.Chunk, Score = scored[i].Score });

        return results;
    }
}
