using System.Globalization;
using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Storage;

/// <summary>
/// Federates multiple <see cref="IVectorStore"/> instances behind a single store.
/// Searches fan out to all stores concurrently and are merged with Reciprocal Rank
/// Fusion; writes and deletes go to the primary store only
/// (<see cref="FederatedStoreOptions.PrimaryIndex"/>) — secondary stores are never
/// modified. A failing store is skipped with a warning; the search only throws when
/// every store failed.
/// </summary>
/// <remarks>
/// Each merged result's <see cref="TextChunk.Metadata"/> gains a <c>source.store</c>
/// entry naming the store it came from (<see cref="FederatedStoreOptions.StoreNames"/>
/// or the store index). <b>Search</b> federation is dense-only: <c>IHybridSearchable</c> and the
/// other search capabilities of the underlying stores are not federated, because merging two
/// backends' fusion scores means merging two incomparable scales. The one search capability it
/// declares for itself is <see cref="IScoreScaleAware"/>: merged scores are RRF, so they are
/// <see cref="ScoreScale.OpaqueRanking"/>.
/// <para>
/// <see cref="IChunkLookup"/> is federated, and is the exception that shows what the rule is
/// about. It returns chunks by identity, so there is nothing to merge and no scale to reconcile —
/// the union of what the stores hold under those keys is simply the answer. A store that does not
/// support it contributes nothing rather than failing the lookup.
/// </para>
/// </remarks>
public sealed class FederatedVectorStore : IVectorStore, IScoreScaleAware, IChunkLookup, IChunkEmbeddingLookup, IChunkMetadataCountable, IChunkMetadataWritable, ISparseVectorHolder
{
    private const string SourceStoreMetadataKey = "source.store";

    private readonly IReadOnlyList<IVectorStore> _stores;
    private readonly FederatedStoreOptions _options;
    private readonly ILogger<FederatedVectorStore>? _logger;

    public FederatedVectorStore(
        IReadOnlyList<IVectorStore> stores,
        FederatedStoreOptions options,
        ILogger<FederatedVectorStore>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(stores);
        ArgumentNullException.ThrowIfNull(options);
        if (stores.Count < 2)
        {
            throw new ArgumentException(
                $"Federation requires at least 2 stores, got {stores.Count}. Use the store directly instead.",
                nameof(stores));
        }
        if (options.PrimaryIndex < 0 || options.PrimaryIndex >= stores.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.PrimaryIndex,
                $"{nameof(FederatedStoreOptions)}.{nameof(FederatedStoreOptions.PrimaryIndex)} must be within [0, {stores.Count - 1}].");
        }
        if (options.RrfK < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.RrfK,
                $"{nameof(FederatedStoreOptions)}.{nameof(FederatedStoreOptions.RrfK)} must be at least 1.");
        }
        if (options.StoreNames is { } names && names.Count != stores.Count)
        {
            throw new ArgumentException(
                $"{nameof(FederatedStoreOptions)}.{nameof(FederatedStoreOptions.StoreNames)} has {names.Count} name(s) for {stores.Count} store(s); counts must match.",
                nameof(options));
        }

        _stores = stores;
        _options = options;
        _logger = logger;
    }

    /// <summary>
    /// Always <see cref="ScoreScale.OpaqueRanking"/>. Merged scores are Reciprocal Rank
    /// Fusion sums — <c>1 / (RrfK + rank)</c> per contributing store, so at most about
    /// <c>0.033</c> for two stores with the default <c>RrfK</c> of 60 — not similarities.
    /// Ranking them is meaningful; thresholding them is not. This is not delegated to the
    /// underlying stores: their scales are lost in fusion regardless of what they were.
    /// </summary>
    public ScoreScale ScoreScale => ScoreScale.OpaqueRanking;

    /// <summary>Stores the chunks in the primary store only.</summary>
    public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
        _stores[_options.PrimaryIndex].StoreAsync(chunks, cancellationToken);

    /// <summary>Deletes from the primary store only — secondary stores are not touched.</summary>
    public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
        _stores[_options.PrimaryIndex].DeleteByDocumentIdAsync(documentId, cancellationToken);

    /// <summary>Whether the primary store, which receives every write and delete, supports it.</summary>
    public bool SupportsDeleteFromChunkIndex => _stores[_options.PrimaryIndex].SupportsDeleteFromChunkIndex;

    /// <summary>Deletes the document's tail from the primary store, like every other delete.</summary>
    /// <inheritdoc cref="IVectorStore.DeleteByDocumentIdAsync(string, int, CancellationToken)"/>
    public Task DeleteByDocumentIdAsync(string documentId, int fromChunkIndex, CancellationToken cancellationToken = default) =>
        _stores[_options.PrimaryIndex].DeleteByDocumentIdAsync(documentId, fromChunkIndex, cancellationToken);

    /// <summary>Whether the primary store, which receives every write, can hold sparse vectors.</summary>
    bool ISparseVectorHolder.HoldsSparseVectors => DocumentReplacement.HoldsSparseVectors(_stores[_options.PrimaryIndex]);

    /// <summary>Whether a dense write to the primary store replaces its sparse vectors too.</summary>
    bool ISparseVectorHolder.DenseWriteReplacesSparseVectors =>
        DocumentReplacement.DenseWriteReplacesSparseVectors(_stores[_options.PrimaryIndex]);

    /// <summary>Whether the primary store, which receives every write, can clear sparse vectors.</summary>
    bool ISparseVectorHolder.SupportsDeleteSparseVectors =>
        DocumentReplacement.SupportsDeleteSparseVectors(_stores[_options.PrimaryIndex]);

    /// <summary>Clears the range of sparse vectors in the primary store, like every other delete.</summary>
    Task ISparseVectorHolder.DeleteSparseVectorsAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken) =>
        DocumentReplacement.DeleteSparseVectorsAsync(
            _stores[_options.PrimaryIndex], documentId, fromChunkIndex, toChunkIndex, cancellationToken);

    /// <summary>Whether the primary store, which receives every write and delete, supports it.</summary>
    public bool SupportsDeleteChunkIndexRange => _stores[_options.PrimaryIndex].SupportsDeleteChunkIndexRange;

    /// <summary>Deletes the range from the primary store, like every other delete.</summary>
    /// <inheritdoc cref="IVectorStore.DeleteByDocumentIdAsync(string, int, int, CancellationToken)"/>
    public Task DeleteByDocumentIdAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default) =>
        _stores[_options.PrimaryIndex].DeleteByDocumentIdAsync(documentId, fromChunkIndex, toChunkIndex, cancellationToken);

    /// <summary>Whether any federated store can serve chunk lookups.</summary>
    /// <remarks>
    /// Any, not all: a federation whose second store cannot do keyed reads still answers from its
    /// first, and the alternative — reporting no capability because one member lacks it — would
    /// lose chunks that are demonstrably reachable.
    /// </remarks>
    public bool SupportsChunkLookup
    {
        get
        {
            for (var i = 0; i < _stores.Count; i++)
            {
                if (_stores[i] is IChunkLookup { SupportsChunkLookup: true })
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Whether a lookup resolves every chunk in every federated store.</summary>
    /// <remarks>
    /// All, not any, unlike <see cref="SupportsChunkLookup"/>, and asked of each member in turn, so a
    /// nested federation or a decorated member answers for what it holds.
    /// </remarks>
    public bool SupportsLookupOfEveryChunk
    {
        get
        {
            for (var i = 0; i < _stores.Count; i++)
            {
                if (_stores[i] is not IChunkLookup { SupportsLookupOfEveryChunk: true })
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// First store to hold a key wins, in registration order, so a chunk present in two stores is
    /// returned once. Unlike <see cref="SearchAsync"/> this does not throw when every store fails,
    /// because a key that is nowhere and a store that cannot answer are the same outcome to the
    /// caller: no chunk. Local search treats a missing chunk as a deleted document, not an error.
    /// </remarks>
    public async Task<IReadOnlyList<TextChunk>> GetChunksAsync(
        IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);

        var found = new Dictionary<ChunkKey, TextChunk>(keys.Count);

        for (var i = 0; i < _stores.Count; i++)
        {
            if (_stores[i] is not IChunkLookup { SupportsChunkLookup: true } lookup)
            {
                continue;
            }

            var chunks = await lookup.GetChunksAsync(keys, cancellationToken).ConfigureAwait(false);
            for (var j = 0; j < chunks.Count; j++)
            {
                var chunk = chunks[j];
                _ = found.TryAdd(new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex), chunk);
            }
        }

        return found.Values.ToList();
    }

    /// <summary>Whether every federated store can return stored embeddings.</summary>
    /// <remarks>
    /// All, not any, unlike <see cref="SupportsChunkLookup"/>: a member that cannot answer may hold
    /// the chunk with another vector, and the lookup could not tell.
    /// </remarks>
    public bool SupportsChunkEmbeddingLookup
    {
        get
        {
            for (var i = 0; i < _stores.Count; i++)
            {
                if (_stores[i] is not IChunkEmbeddingLookup { SupportsChunkEmbeddingLookup: true })
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A chunk that the stores hold with different vectors is left out, so the caller embeds it. A
    /// search hit comes from one store, possibly the only one its filter let through, and a key does
    /// not say which. Taking the first store's vector, as <see cref="GetChunksAsync"/> takes its
    /// chunk, could let a store that did not supply the hit decide what is selected.
    /// </remarks>
    public async Task<IReadOnlyList<EmbeddedChunk>> GetEmbeddedChunksAsync(
        IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);

        if (!SupportsChunkEmbeddingLookup)
        {
            return [];
        }

        var found = new Dictionary<ChunkKey, EmbeddedChunk>(keys.Count);
        var disputed = new HashSet<ChunkKey>();

        for (var i = 0; i < _stores.Count; i++)
        {
            var chunks = await ((IChunkEmbeddingLookup)_stores[i])
                .GetEmbeddedChunksAsync(keys, cancellationToken).ConfigureAwait(false);
            for (var j = 0; j < chunks.Count; j++)
            {
                var chunk = chunks[j].Chunk;
                var key = new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex);
                if (!found.TryAdd(key, chunks[j])
                    && !found[key].Embedding.Span.SequenceEqual(chunks[j].Embedding.Span))
                {
                    _ = disputed.Add(key);
                }
            }
        }

        foreach (var key in disputed)
        {
            _ = found.Remove(key);
        }

        return found.Values.ToList();
    }

    /// <summary>Whether every federated store can count chunks by metadata.</summary>
    /// <remarks>
    /// All, not any, unlike <see cref="SupportsChunkLookup"/>: a sum that leaves out one store
    /// understates the count, and the count exists to say how many chunks a guard will hide.
    /// </remarks>
    public bool SupportsMetadataCount
    {
        get
        {
            for (var i = 0; i < _stores.Count; i++)
            {
                if (_stores[i] is not IChunkMetadataCountable { SupportsMetadataCount: true })
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The sum over every store. A chunk stored in two stores is counted twice, as it is searched
    /// twice. Throws <see cref="NotSupportedException"/> when any store cannot count; check
    /// <see cref="SupportsMetadataCount"/> first.
    /// </remarks>
    /// <exception cref="NotSupportedException">A federated store cannot count by metadata.</exception>
    public async Task<long> CountChunksMissingKeyAsync(
        string key, IDictionary<string, MetadataValue>? filter, CancellationToken cancellationToken = default)
    {
        long total = 0;
        for (var i = 0; i < _stores.Count; i++)
        {
            if (_stores[i] is not IChunkMetadataCountable { SupportsMetadataCount: true } countable)
            {
                throw new NotSupportedException(
                    $"{_stores[i].GetType().Name} cannot count chunks by metadata: it does not implement {nameof(IChunkMetadataCountable)}.");
            }

            total += await countable.CountChunksMissingKeyAsync(key, filter, cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

    /// <summary>Whether every federated store can set chunk metadata.</summary>
    /// <remarks>
    /// All, not any, like <see cref="SupportsMetadataCount"/>: a write that skips one store leaves
    /// its chunks untagged while reporting success.
    /// </remarks>
    public bool SupportsMetadataWrite
    {
        get
        {
            for (var i = 0; i < _stores.Count; i++)
            {
                if (_stores[i] is not IChunkMetadataWritable { SupportsMetadataWrite: true })
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The sum over every store; a chunk stored in two stores counts twice. Throws
    /// <see cref="NotSupportedException"/> when any store cannot set metadata.
    /// </remarks>
    /// <exception cref="NotSupportedException">A federated store cannot set metadata.</exception>
    public async Task<long> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        var writables = RequireWritableStores();
        long total = 0;
        foreach (var writable in writables)
        {
            total += await writable.CountChunksToSetAsync(key, value, filter, overwrite, cancellationToken)
                .ConfigureAwait(false);
        }

        return total;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Writes to each store in turn and returns the sum. Every store is checked before the first
    /// write, so a store without the capability fails the call before any store changes. A store
    /// that fails mid-way leaves the stores before it written; the write is idempotent, so running
    /// it again finishes the job.
    /// </remarks>
    /// <exception cref="NotSupportedException">A federated store cannot set metadata.</exception>
    public async Task<long> SetChunkMetadataAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        var writables = RequireWritableStores();
        long total = 0;
        foreach (var writable in writables)
        {
            total += await writable.SetChunkMetadataAsync(key, value, filter, overwrite, cancellationToken)
                .ConfigureAwait(false);
        }

        return total;
    }

    private List<IChunkMetadataWritable> RequireWritableStores()
    {
        var writables = new List<IChunkMetadataWritable>(_stores.Count);
        for (var i = 0; i < _stores.Count; i++)
        {
            if (_stores[i] is not IChunkMetadataWritable { SupportsMetadataWrite: true } writable)
            {
                throw new NotSupportedException(
                    $"{_stores[i].GetType().Name} cannot set chunk metadata: it does not implement {nameof(IChunkMetadataWritable)}.");
            }

            writables.Add(writable);
        }

        return writables;
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var perStore = await FanOutAsync(queryEmbedding, options, cancellationToken).ConfigureAwait(false);
        ThrowIfAllFailed(perStore);
        return MergeByRrf(perStore, options.TopK);
    }

    private Task<(IReadOnlyList<SearchResult>? Results, Exception? Error)[]> FanOutAsync(
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken)
    {
        var tasks = new Task<(IReadOnlyList<SearchResult>? Results, Exception? Error)>[_stores.Count];
        for (int i = 0; i < _stores.Count; i++)
            tasks[i] = SearchStoreAsync(i, queryEmbedding, options, cancellationToken);
        return Task.WhenAll(tasks);
    }

    private async Task<(IReadOnlyList<SearchResult>? Results, Exception? Error)> SearchStoreAsync(
        int storeIndex,
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            var results = await _stores[storeIndex].SearchAsync(queryEmbedding, options, cancellationToken).ConfigureAwait(false);
            return (results, null);
        }
        // Only the caller's cancellation aborts the federated search. A store-internal
        // OperationCanceledException (e.g. an HttpClient/gRPC deadline surfacing as
        // TaskCanceledException) is a per-store failure and falls through to the skip path.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                RagPipelineLog.FederatedStoreSearchFailed(_logger, StoreLabel(storeIndex), ex);
            return (null, ex);
        }
    }

    private void ThrowIfAllFailed((IReadOnlyList<SearchResult>? Results, Exception? Error)[] perStore)
    {
        foreach (var (results, _) in perStore)
        {
            if (results is not null) return;
        }

        var labels = new string[_stores.Count];
        for (int i = 0; i < _stores.Count; i++)
            labels[i] = StoreLabel(i);

        var errors = new List<Exception>(perStore.Length);
        foreach (var (_, error) in perStore)
        {
            if (error is not null) errors.Add(error);
        }

        throw new InvalidOperationException(
            $"All federated vector stores failed to serve the search: {string.Join(", ", labels)}.",
            new AggregateException(errors));
    }

    /// <summary>
    /// N-way RRF (RrfMerger semantics, generalised): each hit contributes
    /// <c>1 / (k + rank)</c> with 1-based per-store ranks; the chunk instance is kept from
    /// the first store that returned it. Ties on the merged score are broken
    /// deterministically: lower store index of first appearance wins, then lower per-store
    /// rank in that store.
    /// </summary>
    private IReadOnlyList<SearchResult> MergeByRrf((IReadOnlyList<SearchResult>? Results, Exception? Error)[] perStore, int topK)
    {
        if (topK <= 0) return [];
        int k = _options.RrfK;

        var rrfScores = new Dictionary<(string docId, int chunkIndex), double>();
        var firstHit = new Dictionary<(string docId, int chunkIndex), (TextChunk chunk, int storeIndex, int rank)>();

        for (int s = 0; s < perStore.Length; s++)
        {
            var hits = perStore[s].Results;
            if (hits is null) continue;
            for (int rank = 0; rank < hits.Count; rank++)
            {
                var chunk = hits[rank].Chunk;
                var key = ((string)chunk.DocumentId, chunk.ChunkIndex);
                var contrib = 1.0 / (k + rank + 1);
                rrfScores[key] = rrfScores.TryGetValue(key, out var existing) ? existing + contrib : contrib;
                firstHit.TryAdd(key, (chunk, s, rank));
            }
        }

        var sorted = new List<(double score, TextChunk chunk, int storeIndex, int rank)>(rrfScores.Count);
        foreach (var (key, score) in rrfScores)
        {
            var (chunk, storeIndex, rank) = firstHit[key];
            sorted.Add((score, chunk, storeIndex, rank));
        }
        sorted.Sort(static (a, b) =>
        {
            var byScore = b.score.CompareTo(a.score);
            if (byScore != 0) return byScore;
            var byStore = a.storeIndex.CompareTo(b.storeIndex);
            return byStore != 0 ? byStore : a.rank.CompareTo(b.rank);
        });

        var count = Math.Min(topK, sorted.Count);
        var results = new List<SearchResult>(count);
        for (int i = 0; i < count; i++)
            results.Add(new SearchResult { Chunk = TagSource(sorted[i].chunk, sorted[i].storeIndex), Score = sorted[i].score });
        return results;
    }

    /// <summary>
    /// Returns a copy of the chunk with <c>source.store</c> stamped into a fresh metadata
    /// dictionary — the source store's chunk (and its metadata) is never mutated.
    /// </summary>
    private TextChunk TagSource(TextChunk chunk, int storeIndex)
    {
        var metadata = new Dictionary<string, MetadataValue>(chunk.Metadata, StringComparer.Ordinal)
        {
            [SourceStoreMetadataKey] = StoreLabel(storeIndex),
        };
        return chunk with { Metadata = metadata };
    }

    private string StoreLabel(int storeIndex) =>
        _options.StoreNames is { } names ? names[storeIndex] : storeIndex.ToString(CultureInfo.InvariantCulture);
}
