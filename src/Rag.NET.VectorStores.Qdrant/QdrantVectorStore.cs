using Qdrant.Client;
using Qdrant.Client.Grpc;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;
using Rag.NET.VectorStores;
using static Qdrant.Client.Grpc.Conditions;

namespace Rag.NET.Qdrant;

/// <summary>
/// Qdrant-backed <see cref="IVectorStore"/> (dense vectors only). For SPLADE sparse vector
/// support use <see cref="QdrantSparseVectorStore"/> — deliberately a separate type so an
/// <c>is ISparseSearchable</c> capability probe on the registered store is honest: a
/// dense-only Qdrant store never advertises sparse support, and the ingestion/retrieval
/// pipelines skip sparse work entirely instead of computing vectors that could never be
/// stored.
/// </summary>
public class QdrantVectorStore
    : IVectorStore, ICollectionManageable, IChunkLookup, IChunkMetadataCountable, IChunkMetadataWritable, IDisposable
{
    private readonly VectorStoreInitialisationGate _initGate = new();

    private protected QdrantClient Client { get; }
    private protected string CollectionName { get; }
    private protected int VectorDimensions { get; }

    public QdrantVectorStore(string host, int port, string collectionName, int vectorDimensions = 1536)
    {
        Client = new QdrantClient(host, port);
        CollectionName = collectionName;
        VectorDimensions = vectorDimensions;
    }

    public virtual async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var exists = await Client.CollectionExistsAsync(CollectionName, cancellationToken)
            .ConfigureAwait(false);

        if (!exists)
        {
            await CreateCollectionCoreAsync(CollectionName, VectorDimensions, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Runs <see cref="InitializeAsync"/> once, on the first operation that needs the collection (#353).</summary>
    private Task EnsureInitialisedAsync(CancellationToken cancellationToken) =>
        _initGate.EnsureInitialisedAsync(InitializeAsync, cancellationToken);

    public async Task StoreAsync(
        IReadOnlyList<EmbeddedChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.upsert");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", CollectionName);
        activity?.SetRagNetTag("ragnet.vectorstore.batch.size", chunks.Count);

        await EnsureInitialisedAsync(cancellationToken).ConfigureAwait(false);

        var points = new List<PointStruct>();

        foreach (var chunk in chunks)
        {
            var pointId = DeterministicPointId((string)chunk.Chunk.DocumentId, chunk.Chunk.ChunkIndex);

            points.Add(new PointStruct
            {
                Id = pointId,
                Vectors = chunk.Embedding.ToArray(),
                Payload =
                {
                    ["text"] = chunk.Chunk.Text,
                    ["document_id"] = (string)chunk.Chunk.DocumentId,
                    ["chunk_index"] = chunk.Chunk.ChunkIndex,
                    ["metadata"] = MetadataSerializer.SerializeMetadata(chunk.Chunk.Metadata),
                },
            });

            // Per-key native copies for server-side filtering; the serialized "metadata" field
            // above stays the round-trip authority. Values keep their type: numbers become
            // Qdrant doubles, booleans booleans; dates ride as sentinel-prefixed ISO strings
            // (Qdrant's gRPC payload has no date type) so they never collide with a plain
            // string that merely looks like a date.
            foreach (var kvp in chunk.Chunk.Metadata)
            {
                points[^1].Payload[$"meta_{kvp.Key}"] = ToPayloadValue(kvp.Value);
            }
        }

        await Client.UpsertAsync(CollectionName, points, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.search");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", CollectionName);

        await EnsureInitialisedAsync(cancellationToken).ConfigureAwait(false);

        var results = await RetrievalSpan.TraceAsync(CollectionName, () => Client.QueryAsync(
            CollectionName,
            query: queryEmbedding.ToArray(),
            filter: BuildMetadataFilter(options.MetadataFilter),
            scoreThreshold: (float)options.MinScore,
            limit: (ulong)options.TopK,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var mapped = results.Select(MapScoredPoint).ToList();
        activity?.SetRagNetTag("ragnet.vectorstore.result.count", mapped.Count);
        return mapped;
    }

    public Task DeleteByDocumentIdAsync(
        string documentId,
        CancellationToken cancellationToken = default) =>
        DeleteAsync(MatchKeyword("document_id", documentId), cancellationToken);

    /// <inheritdoc />
    public bool SupportsDeleteFromChunkIndex => true;

    /// <inheritdoc />
    public Task DeleteByDocumentIdAsync(
        string documentId,
        int fromChunkIndex,
        CancellationToken cancellationToken = default)
    {
        var filter = new Filter();
        filter.Must.Add(MatchKeyword("document_id", documentId));
        filter.Must.Add(Range("chunk_index", new global::Qdrant.Client.Grpc.Range { Gte = fromChunkIndex }));
        return DeleteTailAsync(documentId, filter, cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteChunkIndexRange => true;

    /// <inheritdoc />
    /// <remarks>
    /// The document's points still under a random id go too, at any index, as the tail delete
    /// removes them.
    /// </remarks>
    public Task DeleteByDocumentIdAsync(
        string documentId,
        int fromChunkIndex,
        int toChunkIndex,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fromChunkIndex, toChunkIndex);
        var filter = new Filter();
        filter.Must.Add(MatchKeyword("document_id", documentId));
        filter.Must.Add(Range("chunk_index", new global::Qdrant.Client.Grpc.Range { Gte = fromChunkIndex, Lte = toChunkIndex }));
        return DeleteTailAsync(documentId, filter, cancellationToken);
    }

    /// <summary>
    /// Deletes the tail, then the document's points still under a random id from before
    /// <see cref="MigratePointIdsAsync"/>. A write never replaces those, so after the document is
    /// stored again they are stale copies, at any index.
    /// </summary>
    private async Task DeleteTailAsync(string documentId, Filter tail, CancellationToken cancellationToken)
    {
        await DeleteAsync(tail, cancellationToken).ConfigureAwait(false);

        var legacy = new List<PointId>();
        PointId? offset = null;
        try
        {
            do
            {
                var page = await Client.ScrollAsync(
                    CollectionName,
                    filter: MatchKeyword("document_id", documentId),
                    limit: MigrationPageSize,
                    offset: offset,
                    payloadSelector: new WithPayloadSelector
                    {
                        Include = new PayloadIncludeSelector { Fields = { "document_id", "chunk_index" } },
                    },
                    vectorsSelector: false,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                foreach (var point in page.Result)
                {
                    if (DerivedIdOf(point) is { } derived
                        && !(point.Id.HasUuid && Guid.TryParse(point.Id.Uuid, out var id) && id == derived))
                    {
                        legacy.Add(point.Id);
                    }
                }

                offset = page.NextPageOffset;
            }
            while (offset is not null);
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.NotFound)
        {
            // No collection: the tail delete above found the same, and there is nothing to scan.
            if (await Client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
                throw;
            return;
        }

        if (legacy.Count > 0)
        {
            await Client.DeleteAsync(CollectionName, legacy, wait: true, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task DeleteAsync(Filter filter, CancellationToken cancellationToken)
    {
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.delete");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", CollectionName);
        // Deliberately no first-use initialisation here: a delete has nothing to delete from a
        // collection that does not exist, and provisioning one to satisfy it would be pure waste —
        // on pgvector an inline HNSW build under a write-blocking lock, triggered by a delete (#353).

        try
        {
            await Client.DeleteAsync(
                collectionName: CollectionName,
                filter: filter,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode == Grpc.Core.StatusCode.NotFound)
        {
            // No collection yet: nothing has been stored, so there is nothing to delete (#1210).
            // NotFound is checked against the collection rather than trusted, so a NotFound with
            // another cause is not swallowed.
            if (await Client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
                throw;
        }
    }

    public async Task CreateCollectionAsync(
        string name,
        int vectorDimensions,
        CancellationToken cancellationToken = default)
    {
        await CreateCollectionCoreAsync(name, vectorDimensions, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteCollectionAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await Client.DeleteCollectionAsync(name, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (QdrantException)
        {
            // Qdrant answers result:false when the collection does not exist, which
            // QdrantClient surfaces as a QdrantException. The ICollectionManageable contract
            // makes delete-of-missing a no-op, so absorb exactly that case: if the collection
            // is still there, the delete genuinely failed and the exception stands.
            if (await Client.CollectionExistsAsync(name, cancellationToken).ConfigureAwait(false))
                throw;
        }

        // Dropping the bound collection makes "already initialised" false again.
        if (string.Equals(name, CollectionName, StringComparison.Ordinal))
            _initGate.Reset();
    }

    public async Task<bool> CollectionExistsAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        return await Client.CollectionExistsAsync(name, cancellationToken)
            .ConfigureAwait(false);
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            Client.Dispose();
            _initGate.Dispose();
        }
    }

    /// <summary>
    /// Deterministic point id per <c>(DocumentId, ChunkIndex)</c>, so a chunk stored again replaces
    /// its point instead of adding a second one (#1196), and the sparse store's vector updates
    /// address the point the dense upsert wrote. Delegates to the shared
    /// <see cref="DeterministicChunkId"/> derivation, also used by the Weaviate store; see its
    /// PERSISTENT STORAGE CONTRACT. The pinned-value unit test lives in this store's suite.
    /// Earlier versions stored random ids; <see cref="MigratePointIdsAsync"/> moves those points.
    /// </summary>
    internal static Guid DeterministicPointId(string documentId, int chunkIndex) =>
        DeterministicChunkId.Derive(documentId, chunkIndex);

    /// <summary>Points read per scroll page by <see cref="MigratePointIdsAsync"/>.</summary>
    private const uint MigrationPageSize = 256;

    /// <summary>
    /// Moves every point stored under a random id to the id derived from its
    /// <c>(document_id, chunk_index)</c>. Run it once on a collection written by an earlier version,
    /// which gave every point a random id, before anything stores chunks again without deleting
    /// their document first, such as <c>GraphChunkReembedder.ReembedAllAsync</c> on a graph chunk
    /// store shared with the documents. Without it, such a write leaves the old point beside the new.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each moved point keeps its payload and vectors, named sparse vectors included. When the
    /// derived point already exists, the random-id point is deleted instead: the derived one was
    /// stored after the upgrade and is the newer copy. When an earlier version stored a chunk twice,
    /// one copy is moved and the other deleted; Qdrant records no write time, so which copy survives
    /// is not defined. A point without a string <c>document_id</c> and an integer
    /// <c>chunk_index</c> in its payload was not written by this store and is left alone.
    /// </para>
    /// <para>
    /// A page is written before its old points are deleted, so an interrupted run leaves at most a
    /// duplicate, and running it again finishes the work. A second run finds nothing to move. Run it
    /// while nothing writes to the collection: a chunk stored between the read of a page and its
    /// write can be overwritten by the copy being moved. Like <see cref="DeleteByDocumentIdAsync"/>
    /// it does not create a missing collection.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Cancels the migration between requests.</param>
    /// <returns>How many points were moved and how many duplicates were deleted.</returns>
    public async Task<QdrantPointIdMigrationResult> MigratePointIdsAsync(CancellationToken cancellationToken = default)
    {
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.migrate_point_ids");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", CollectionName);

        if (!await Client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
            return new QdrantPointIdMigrationResult(0, 0);

        long moved = 0;
        long removed = 0;
        PointId? offset = null;

        do
        {
            var page = await Client.ScrollAsync(
                CollectionName,
                limit: MigrationPageSize,
                offset: offset,
                payloadSelector: true,
                vectorsSelector: true,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var (pageMoved, pageRemoved) = await MigratePageAsync(page.Result, cancellationToken).ConfigureAwait(false);
            moved += pageMoved;
            removed += pageRemoved;
            offset = page.NextPageOffset;
        }
        while (offset is not null);

        activity?.SetRagNetTag("ragnet.vectorstore.migration.moved", moved);
        activity?.SetRagNetTag("ragnet.vectorstore.migration.duplicates_removed", removed);
        return new QdrantPointIdMigrationResult(moved, removed);
    }

    /// <summary>
    /// Moves one page's random-id points: writes each chunk key's derived point unless it exists,
    /// then deletes the random-id points. Returns how many were moved and how many only deleted.
    /// </summary>
    private async Task<(long Moved, long Removed)> MigratePageAsync(
        IReadOnlyList<RetrievedPoint> page, CancellationToken cancellationToken)
    {
        var candidates = new List<(RetrievedPoint Point, Guid Derived)>();
        foreach (var point in page)
        {
            if (DerivedIdOf(point) is { } derived
                && !(point.Id.HasUuid && Guid.TryParse(point.Id.Uuid, out var id) && id == derived))
            {
                candidates.Add((point, derived));
            }
        }

        if (candidates.Count == 0)
            return (0, 0);

        var existing = await Client.RetrieveAsync(
            CollectionName,
            [.. candidates.Select(c => c.Derived).Distinct()],
            withPayload: false,
            withVectors: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var taken = existing.Select(point => Guid.Parse(point.Id.Uuid)).ToHashSet();
        var moves = new List<PointStruct>();
        foreach (var (point, derived) in candidates)
        {
            if (taken.Add(derived))
                moves.Add(new PointStruct { Id = derived, Payload = { point.Payload }, Vectors = ToVectors(point) });
        }

        if (moves.Count > 0)
            await Client.UpsertAsync(CollectionName, moves, wait: true, cancellationToken: cancellationToken).ConfigureAwait(false);

        await Client.DeleteAsync(
            CollectionName,
            [.. candidates.Select(c => c.Point.Id)],
            wait: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return (moves.Count, candidates.Count - moves.Count);
    }

    /// <summary>The derived id of a point this store wrote, or null when its payload holds no chunk key.</summary>
    private static Guid? DerivedIdOf(RetrievedPoint point)
    {
        if (!point.Payload.TryGetValue("document_id", out var documentId)
            || documentId.KindCase != Value.KindOneofCase.StringValue
            || !point.Payload.TryGetValue("chunk_index", out var chunkIndex)
            || chunkIndex.KindCase != Value.KindOneofCase.IntegerValue
            || chunkIndex.IntegerValue is < int.MinValue or > int.MaxValue)
        {
            return null;
        }

        return DeterministicPointId(documentId.StringValue, (int)chunkIndex.IntegerValue);
    }

    /// <summary>A read point's vectors as an upsert's input, named vectors included.</summary>
    internal Vectors ToVectors(RetrievedPoint point)
    {
        var output = point.Vectors;
        switch (output?.VectorsOptionsCase)
        {
            case VectorsOutput.VectorsOptionsOneofCase.Vector:
                return new Vectors { Vector = ToVector(output.Vector) };
            case VectorsOutput.VectorsOptionsOneofCase.Vectors:
                var named = new NamedVectors();
                foreach (var (name, vector) in output.Vectors.Vectors)
                    named.Vectors.Add(name, ToVector(vector));
                return new Vectors { Vectors_ = named };
            default:
                throw new InvalidOperationException(
                    $"Qdrant point {point.Id} in collection '{CollectionName}' was read without vectors, so it cannot be moved.");
        }
    }

    /// <summary>One read vector as an upsert's input, keeping its kind.</summary>
    internal static Vector ToVector(VectorOutput output) => output.VectorCase switch
    {
        VectorOutput.VectorOneofCase.Sparse => new Vector { Sparse = output.Sparse },
        VectorOutput.VectorOneofCase.MultiDense => new Vector { MultiDense = output.MultiDense },
        _ => new Vector { Dense = output.GetDenseVector() },
    };

    /// <summary>
    /// Creates a collection. Dense-only by default; <see cref="QdrantSparseVectorStore"/>
    /// overrides to add the named sparse vector config.
    /// </summary>
    private protected virtual async Task CreateCollectionCoreAsync(
        string name, int vectorDimensions, CancellationToken cancellationToken)
    {
        await Client.CreateCollectionAsync(
            name,
            new VectorParams { Size = (ulong)vectorDimensions, Distance = Distance.Cosine },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The <c>meta_*</c> payload value for one metadata value, keeping its type.</summary>
    private protected static Value ToPayloadValue(MetadataValue value) => value.Kind switch
    {
        MetadataValueKind.Number => value.NumberValue,
        MetadataValueKind.Boolean => value.BooleanValue,
        MetadataValueKind.DateTimeOffset => MetadataDateFormat.EncodeSentinel(value.DateTimeOffsetValue),
        _ => value.StringValue,
    };

    /// <summary>
    /// Typed equality conditions per filter pair. Strings and (sentinel-encoded) dates use
    /// keyword match, booleans boolean match; numbers use a closed range (<c>gte = lte</c>)
    /// because Qdrant's match condition has no double form. Metadata stored before values
    /// carried types is all strings, so non-string filters do not match it until re-ingested.
    /// </summary>
    /// <summary>
    /// Returns the chunks for the given keys, in one scroll. Missing keys are simply absent (#318).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is a payload filter, not a point-id fetch.</b> Points are stored under
    /// <see cref="DeterministicPointId"/>, but a collection written by an earlier version holds points with
    /// random ids until <see cref="MigratePointIdsAsync"/> moves them. The payload carries
    /// <c>(document_id, chunk_index)</c> on every point either way, so the lookup filters on it and
    /// never consults the id.
    /// </para>
    /// <para>
    /// <b>The pairs are matched as pairs.</b> Each key becomes a nested <c>must</c> of
    /// <c>document_id</c> and <c>chunk_index</c>, and those go into one <c>should</c> — so a key
    /// naming a document that exists at an index that does not cannot pull in another document's
    /// chunk at that index. Filtering on the two fields independently would do exactly that.
    /// </para>
    /// <para>
    /// <b><c>Scroll</c> rather than <c>Query</c>, because there is no query vector.</b> The whole
    /// point of this capability is that the chunks are chosen by graph provenance and no vector
    /// returns them. The limit is the key count: at most one point can match each key, since
    /// <c>(document_id, chunk_index)</c> is unique per stored chunk.
    /// </para>
    /// <para>
    /// <b>Negative chunk indices are ordinary here.</b>
    /// <c>GraphEntityExtractionBehavior</c> assigns <c>-(i + 1)</c> to synthetic entity and
    /// relationship chunks, so those are exactly the rows GraphRAG asks for; the payload field is a
    /// signed integer and the condition is equality rather than a range.
    /// </para>
    /// </remarks>
    /// <param name="keys">Chunk identities to fetch.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The chunks that exist, in unspecified order.</returns>
    public async Task<IReadOnlyList<TextChunk>> GetChunksAsync(
        IReadOnlyList<ChunkKey> keys,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);

        if (keys.Count == 0)
            return [];

        await EnsureInitialisedAsync(cancellationToken).ConfigureAwait(false);

        var filter = new Filter();
        foreach (var key in keys)
        {
            var pair = new Filter();
            pair.Must.Add(MatchKeyword("document_id", key.DocumentId));
            pair.Must.Add(Match("chunk_index", key.ChunkIndex));
            filter.Should.Add(new Condition { Filter = pair });
        }

        // A key can match more than one point, beside random-id copies from before
        // MigratePointIdsAsync, so one page of keys.Count points can leave keys out. The point under
        // the derived id is the one writes replace, so it is the one returned.
        var chunks = new Dictionary<ChunkKey, TextChunk>(keys.Count);
        PointId? offset = null;
        do
        {
            var page = await Client.ScrollAsync(
                CollectionName,
                filter: filter,
                limit: (uint)keys.Count,
                offset: offset,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            foreach (var point in page.Result)
            {
                var chunk = MapChunk(point.Payload);
                var key = new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex);
                if (point.Id.HasUuid && Guid.TryParse(point.Id.Uuid, out var id)
                    && id == DeterministicPointId(key.DocumentId, key.ChunkIndex))
                {
                    chunks[key] = chunk;
                }
                else
                {
                    _ = chunks.TryAdd(key, chunk);
                }
            }

            offset = page.NextPageOffset;
        }
        while (offset is not null);

        return [.. chunks.Values];
    }

    /// <summary>
    /// Runs after <see cref="SetChunkMetadataAsync"/> reads a page and before it writes it, so a
    /// test can write concurrently in that window. Never set outside tests.
    /// </summary>
    internal Func<CancellationToken, Task>? MetadataPageReadForTesting { get; set; }

    /// <summary>
    /// Runs after <see cref="SetChunkMetadataAsync"/> writes a page and before it reads the page
    /// back. Never set outside tests.
    /// </summary>
    internal Func<CancellationToken, Task>? MetadataPageWrittenForTesting { get; set; }

    /// <summary>
    /// Runs after each pass of <see cref="SetChunkMetadataAsync"/> and before the next. Never set
    /// outside tests.
    /// </summary>
    internal Func<CancellationToken, Task>? MetadataPassWrittenForTesting { get; set; }

    /// <summary>Points read and rewritten per scroll page by <see cref="SetChunkMetadataAsync"/>.</summary>
    private const uint MetadataWritePageSize = 256;

    /// <inheritdoc />
    /// <remarks>
    /// One exact <c>Count</c> with the metadata filter <see cref="SearchAsync"/> applies and
    /// <c>IsEmpty</c> on the key's <c>meta_*</c> payload copy, which exists exactly when the
    /// serialized metadata holds the key. Like <see cref="DeleteByDocumentIdAsync"/> it does not
    /// initialise: before the collection exists the count is zero and nothing is created.
    /// </remarks>
    public async Task<long> CountChunksMissingKeyAsync(
        string key,
        IDictionary<string, MetadataValue>? filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        // Built first, so a key no filter path can address is rejected even without a collection.
        var condition = BuildMetadataFilter(filter) ?? new Filter();
        condition.Must.Add(IsEmpty(MetaFieldPath(key)));

        if (!await Client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
            return 0;

        return (long)await Client.CountAsync(CollectionName, condition, exact: true, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One exact <c>Count</c> with the predicate <see cref="SetChunkMetadataAsync"/> selects by. It
    /// does not initialise: before the collection exists the count is zero and nothing is created.
    /// </remarks>
    public async Task<long> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var selection = BuildMetadataWriteFilter(key, value, filter, overwrite);

        if (!await Client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
            return 0;

        return (long)await Client.CountAsync(
                CollectionName,
                selection,
                exact: true,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>Both copies of the metadata change together.</b> The serialized <c>metadata</c> field is
    /// what every read deserializes, and the <c>meta_*</c> copy is what filters match. A
    /// filter-only <c>set_payload</c> could write the copy but not the serialized field, whose new
    /// value differs per point, so this scrolls the selected points a page at a time and sets both
    /// on each point, in one batch per page. Embeddings and sparse vectors are untouched.
    /// </para>
    /// <para>
    /// <b>Each point's update is conditional on the metadata it read.</b> Its selector matches the
    /// point's id and the exact serialized <c>metadata</c> read a moment before, so a store or
    /// another write that changed the point in between makes the update a no-op instead of
    /// writing stale metadata back. A point skipped that way is read again in the next pass, until
    /// a pass loses nothing, at most <see cref="MaxMetadataWritePasses"/> times. The count is of
    /// the selected points whose metadata afterwards holds the key with this value; a concurrent
    /// write of the same value to the same point counts for both writes.
    /// </para>
    /// <para>
    /// A chunk stored while the write runs may be missed; running the write again picks it up. It
    /// does not initialise: before the collection exists nothing changes, nothing is created and
    /// the result is zero.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// Concurrent writes kept changing selected points for <see cref="MaxMetadataWritePasses"/>
    /// passes.
    /// </exception>
    public async Task<long> SetChunkMetadataAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var selection = BuildMetadataWriteFilter(key, value, filter, overwrite);

        if (!await Client.CollectionExistsAsync(CollectionName, cancellationToken).ConfigureAwait(false))
            return 0;

        // A point can be applied in one pass and, changed again by someone else, in another; it
        // is still one changed chunk.
        var changed = new HashSet<PointId>();

        for (var pass = 1; ; pass++)
        {
            var (selected, applied) = await WriteMetadataPassAsync(selection, key, value, changed, cancellationToken)
                .ConfigureAwait(false);

            if (MetadataPassWrittenForTesting is { } passWritten)
                await passWritten(cancellationToken).ConfigureAwait(false);

            if (selected == applied)
                return changed.Count;

            if (pass == MaxMetadataWritePasses)
            {
                throw new InvalidOperationException(
                    $"Setting '{key}' in Qdrant collection '{CollectionName}': concurrent writes kept changing " +
                    $"{selected - applied} selected point(s) for {MaxMetadataWritePasses} passes. {changed.Count} point(s) " +
                    "were changed; run the write again once the concurrent writes stop.");
            }
        }
    }

    /// <summary>How often <see cref="SetChunkMetadataAsync"/> retries points a concurrent write changed.</summary>
    private const int MaxMetadataWritePasses = 5;

    /// <summary>
    /// One scroll over the selection, writing each page conditionally. Adds the points that now
    /// hold the value to <paramref name="changed"/>, and returns how many points were selected and
    /// how many of those now hold it.
    /// </summary>
    private async Task<(long Selected, long Applied)> WriteMetadataPassAsync(
        Filter selection, string key, MetadataValue value, HashSet<PointId> changed, CancellationToken cancellationToken)
    {
        var payloadSelector = new WithPayloadSelector
        {
            Include = new PayloadIncludeSelector { Fields = { "metadata", "document_id", "chunk_index" } },
        };
        var copy = ToPayloadValue(value);
        long selected = 0;
        long applied = 0;
        PointId? offset = null;

        do
        {
            var page = await Client.ScrollAsync(
                CollectionName,
                filter: selection,
                limit: MetadataWritePageSize,
                offset: offset,
                payloadSelector: payloadSelector,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (page.Result.Count > 0)
            {
                if (MetadataPageReadForTesting is { } pageRead)
                    await pageRead(cancellationToken).ConfigureAwait(false);

                selected += page.Result.Count;
                var appliedIds = await WriteMetadataPageAsync(page.Result, key, value, copy, cancellationToken)
                    .ConfigureAwait(false);
                applied += appliedIds.Count;
                changed.UnionWith(appliedIds);
            }

            offset = page.NextPageOffset;
        }
        while (offset is not null);

        return (selected, applied);
    }

    /// <summary>
    /// Writes one page, each point conditional on the <c>metadata</c> read for it, then reads the
    /// points back and returns the ids of those that now hold <paramref name="value"/> for
    /// <paramref name="key"/>.
    /// </summary>
    /// <remarks>
    /// The read-back checks the key, not the whole blob: another write may add its own key to a
    /// point between this update and the read-back, and the point still counts. The update uses
    /// <see cref="WriteOrderingType.Strong"/>, so on a replicated collection every replica applies
    /// these conditional updates in the order the leader chose.
    /// </remarks>
    private async Task<List<PointId>> WriteMetadataPageAsync(
        IReadOnlyList<RetrievedPoint> page, string key, MetadataValue value, Value copy, CancellationToken cancellationToken)
    {
        var operations = new List<PointsUpdateOperation>(page.Count);
        var ids = new List<PointId>(page.Count);
        foreach (var point in page)
        {
            operations.Add(BuildMetadataWriteOperation(point, key, value, copy));
            ids.Add(point.Id);
        }

        await Client.UpdateBatchAsync(
                CollectionName, operations, wait: true, ordering: WriteOrderingType.Strong, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (MetadataPageWrittenForTesting is { } pageWritten)
            await pageWritten(cancellationToken).ConfigureAwait(false);

        var after = await Client.RetrieveAsync(
            CollectionName,
            ids,
            new WithPayloadSelector { Include = new PayloadIncludeSelector { Fields = { "metadata" } } },
            new WithVectorsSelector { Enable = false },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return [.. after
            .Where(point =>
                point.Payload.TryGetValue("metadata", out var stored)
                && MetadataSerializer.DeserializeMetadata(stored.StringValue) is { IsSuccess: true } read
                && read.Value.TryGetValue(key, out var held)
                && held == value)
            .Select(point => point.Id)];
    }

    /// <summary>
    /// The update that sets <paramref name="key"/> on one point, in both copies, applied only while
    /// the point's serialized <c>metadata</c> is still what was read.
    /// </summary>
    private static PointsUpdateOperation BuildMetadataWriteOperation(
        RetrievedPoint point, string key, MetadataValue value, Value copy)
    {
        var hasMetadata = point.Payload.TryGetValue("metadata", out var serialized);
        var metadata = hasMetadata
            ? MetadataSerializer.DeserializeMetadataOrThrow(
                serialized!.StringValue,
                $"Qdrant point (document '{point.Payload["document_id"].StringValue}', chunk {point.Payload["chunk_index"].IntegerValue}), metadata payload field")
            : new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        metadata[key] = value;
        var updated = MetadataSerializer.SerializeMetadata(metadata);

        var unchanged = new Filter();
        unchanged.Must.Add(new Condition { HasId = new HasIdCondition { HasId = { point.Id } } });
        unchanged.Must.Add(hasMetadata ? MatchKeyword("metadata", serialized!.StringValue) : IsEmpty("metadata"));

        return new PointsUpdateOperation
        {
            SetPayload = new PointsUpdateOperation.Types.SetPayload
            {
                Payload =
                {
                    ["metadata"] = updated,
                    [$"meta_{key}"] = copy,
                },
                PointsSelector = new PointsSelector { Filter = unchanged },
            },
        };
    }

    /// <summary>
    /// The points a metadata write changes: those matching <paramref name="filter"/> that lack the
    /// key, or, with <paramref name="overwrite"/>, do not hold <paramref name="value"/> for it. The
    /// overwrite case negates the same typed equality condition a search filter uses, which a point
    /// without the key also satisfies.
    /// </summary>
    private protected static Filter BuildMetadataWriteFilter(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite)
    {
        var selection = BuildMetadataFilter(filter) ?? new Filter();
        if (overwrite)
        {
            var equal = BuildMetadataFilter(new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { [key] = value })!;
            selection.MustNot.Add(equal.Must);
        }
        else
        {
            selection.Must.Add(IsEmpty(MetaFieldPath(key)));
        }

        return selection;
    }

    /// <summary>
    /// The filter path of a key's <c>meta_*</c> payload field. A filter key is a path, in which a
    /// dot or a bracket reaches into a nested object, while the field is stored flat as
    /// <c>meta_&lt;key&gt;</c>. A key with any character but letters, digits, <c>_</c> and
    /// <c>-</c> is therefore quoted, so <c>source.store</c> addresses <c>"meta_source.store"</c>
    /// rather than a <c>store</c> inside <c>meta_source</c>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The key holds a double quote or a backslash, which Qdrant does not accept inside a quoted key.
    /// </exception>
    private protected static string MetaFieldPath(string key)
    {
        var field = $"meta_{key}";
        if (key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            return field;

        if (key.Contains('"', StringComparison.Ordinal) || key.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Metadata key '{key}' holds a double quote or a backslash, which a Qdrant filter path cannot address.",
                nameof(key));
        }

        return $"\"{field}\"";
    }

    private protected static Filter? BuildMetadataFilter(IDictionary<string, MetadataValue>? metadataFilter)
    {
        if (metadataFilter is not { Count: > 0 })
            return null;

        var filter = new Filter();
        foreach (var kvp in metadataFilter)
        {
            var field = MetaFieldPath(kvp.Key);
            filter.Must.Add(kvp.Value.Kind switch
            {
                MetadataValueKind.Number => Range(field, new global::Qdrant.Client.Grpc.Range
                {
                    Gte = kvp.Value.NumberValue,
                    Lte = kvp.Value.NumberValue,
                }),
                MetadataValueKind.Boolean => Match(field, kvp.Value.BooleanValue),
                MetadataValueKind.DateTimeOffset => MatchKeyword(field, MetadataDateFormat.EncodeSentinel(kvp.Value.DateTimeOffsetValue)),
                _ => MatchKeyword(field, kvp.Value.StringValue),
            });
        }

        return filter;
    }

    private protected static SearchResult MapScoredPoint(ScoredPoint point) => new()
    {
        Chunk = MapChunk(point.Payload),
        Score = point.Score,
    };

    /// <summary>
    /// Materialises a chunk from a point's payload. Shared by search and by the keyed lookup, which
    /// read different point types — <c>ScoredPoint</c> and <c>RetrievedPoint</c> — but the same
    /// fields, so the two must not drift into disagreeing about what a stored chunk is.
    /// </summary>
    /// <param name="payload">The point's payload.</param>
    /// <returns>The chunk it encodes.</returns>
    private protected static TextChunk MapChunk(
        Google.Protobuf.Collections.MapField<string, Value> payload)
    {
        var documentId = payload["document_id"].StringValue;
        var chunkIndex = (int)payload["chunk_index"].IntegerValue;

        var metadata = payload.TryGetValue("metadata", out var metaValue)
            ? MetadataSerializer.DeserializeMetadataOrThrow(
                metaValue.StringValue,
                $"Qdrant point (document '{documentId}', chunk {chunkIndex}), metadata payload field")
            : new Dictionary<string, MetadataValue>(StringComparer.Ordinal);

        return new TextChunk
        {
            Text = payload["text"].StringValue,
            DocumentId = new DocumentId(documentId),
            ChunkIndex = chunkIndex,
            Metadata = metadata,
        };
    }
}
