using Qdrant.Client.Grpc;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;
using static Qdrant.Client.Grpc.Conditions;
// The Qdrant client also declares a Grpc SparseVector message; the Rag.NET contract type wins.
using SparseVector = Rag.NET.Models.SparseVector;

namespace Rag.NET.Qdrant;

/// <summary>
/// Sparse-capable <see cref="QdrantVectorStore"/>: serves <see cref="ISparseSearchable"/>
/// through a named sparse vector ("splade") stored on the same points as the dense vectors.
/// Point ids are deterministic (derived from <c>DocumentId</c>/<c>ChunkIndex</c>, making
/// <see cref="QdrantVectorStore.StoreAsync"/> idempotent per chunk) so
/// <see cref="StoreSparseAsync"/> can attach sparse vectors to points upserted by
/// <c>StoreAsync</c> — call <c>StoreAsync</c> first, as ingestion does.
/// <para>
/// This is a separate type (registered by <c>UseQdrant(..., enableSparseVectors: true)</c>)
/// rather than a flag on <see cref="QdrantVectorStore"/> so the pipelines' capability probe
/// (<c>store is ISparseSearchable</c>) is honest — a dense-only Qdrant store never triggers
/// sparse encoding work.
/// </para>
/// </summary>
public sealed class QdrantSparseVectorStore : QdrantVectorStore, ISparseSearchable
{
    /// <summary>Name of the named sparse vector holding SPLADE weights.</summary>
    internal const string SparseVectorName = "splade";

    public QdrantSparseVectorStore(string host, int port, string collectionName, int vectorDimensions = 1536)
        : base(host, port, collectionName, vectorDimensions)
    {
    }

    /// <summary>
    /// Creates the collection with the sparse vector config when it does not exist. When it
    /// DOES exist, fails fast (<see cref="InvalidOperationException"/>) if it was created
    /// without the "splade" sparse vector — a startup failure beats per-operation warning
    /// spam and a silently diverging point-id scheme.
    /// </summary>
    public override async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var exists = await Client.CollectionExistsAsync(CollectionName, cancellationToken)
            .ConfigureAwait(false);

        if (!exists)
        {
            await CreateCollectionCoreAsync(CollectionName, VectorDimensions, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var info = await Client.GetCollectionInfoAsync(CollectionName, cancellationToken)
            .ConfigureAwait(false);
        var hasSparseConfig =
            info?.Config?.Params?.SparseVectorsConfig?.Map.ContainsKey(SparseVectorName) == true;
        if (!hasSparseConfig)
        {
            throw new InvalidOperationException(
                $"Qdrant collection '{CollectionName}' was created without sparse vector support " +
                $"(missing named sparse vector '{SparseVectorName}'). Delete the collection and re-ingest " +
                "to enable SPLADE — sparse mode also uses deterministic point ids, so existing points " +
                "cannot be upgraded in place.");
        }
    }

    /// <inheritdoc />
    public async Task StoreSparseAsync(
        IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items,
        CancellationToken cancellationToken = default)
    {
        var pointVectors = new List<PointVectors>(items.Count);
        foreach (var (chunk, sparse) in items)
        {
            if (sparse.Count == 0)
                continue; // no terms — nothing to attach

            Vector vector = (sparse.Values.ToArray(), ToUnsignedIndices(sparse));
            pointVectors.Add(new PointVectors
            {
                Id = DeterministicPointId((string)chunk.Chunk.DocumentId, chunk.Chunk.ChunkIndex),
                Vectors = (SparseVectorName, vector),
            });
        }

        if (pointVectors.Count == 0)
            return;

        await Client.UpdateVectorsAsync(CollectionName, pointVectors, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see langword="true"/>: a dense upsert replaces the whole point, so it drops the point's
    /// "splade" vector.
    /// </remarks>
    public bool DenseWriteReplacesSparseVectors => true;

    /// <inheritdoc />
    public bool SupportsDeleteSparseVectors => true;

    /// <inheritdoc />
    /// <remarks>
    /// Removes the "splade" named vector from the points that match the document and the range,
    /// and keeps the points with their dense vectors: <see cref="StoreSparseAsync"/> only updates
    /// points the dense upsert wrote, so no point here is sparse only. The filter matches on the
    /// payload, so a point still under a random id from before
    /// <see cref="QdrantVectorStore.MigratePointIdsAsync"/> is cleared too. A no-op before
    /// <see cref="InitializeAsync"/>: with no collection there is nothing to clear.
    /// </remarks>
    public async Task DeleteSparseVectorsAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fromChunkIndex, toChunkIndex);

        var filter = new Filter();
        filter.Must.Add(MatchKeyword("document_id", documentId));
        filter.Must.Add(Range("chunk_index", new global::Qdrant.Client.Grpc.Range { Gte = fromChunkIndex, Lte = toChunkIndex }));

        try
        {
            await Client.DeleteVectorsAsync(CollectionName, [SparseVectorName], filter, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.NotFound)
        {
            // No collection yet: nothing has been stored, so there is nothing to clear. NotFound is
            // checked against the collection rather than trusted, so another cause is not swallowed.
            if (await Client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
                throw;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
        SparseVector query,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        if (query.Count == 0)
            return [];

        var results = await RetrievalSpan.TraceAsync(CollectionName, () => Client.QueryAsync(
            CollectionName,
            query: (query.Values.ToArray(), ToUnsignedIndices(query)),
            usingVector: SparseVectorName,
            filter: BuildMetadataFilter(options.MetadataFilter),
            scoreThreshold: (float)options.MinScore,
            limit: (ulong)options.TopK,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        return results.Select(MapScoredPoint).ToList();
    }

    private protected override async Task CreateCollectionCoreAsync(
        string name, int vectorDimensions, CancellationToken cancellationToken)
    {
        await Client.CreateCollectionAsync(
            name,
            new VectorParams { Size = (ulong)vectorDimensions, Distance = Distance.Cosine },
            sparseVectorsConfig: new SparseVectorConfig
            {
                Map = { [SparseVectorName] = new SparseVectorParams() },
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static uint[] ToUnsignedIndices(SparseVector sparse)
    {
        var span = sparse.Indices.Span;
        var indices = new uint[span.Length];
        for (var i = 0; i < span.Length; i++)
            indices[i] = (uint)span[i];
        return indices;
    }
}
