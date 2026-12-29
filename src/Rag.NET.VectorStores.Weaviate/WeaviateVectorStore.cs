using System.Globalization;
using System.Runtime.CompilerServices;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;
using Rag.NET.VectorStores;
using ZeroAlloc.Rest;
using ZeroAlloc.Results;

namespace Rag.NET.Weaviate;

/// <summary>
/// Weaviate-backed <see cref="IVectorStore"/> with native BM25+vector hybrid search
/// (<see cref="IHybridSearchable"/>) and class lifecycle management
/// (<see cref="ICollectionManageable"/>). Transport is REST for schema/writes and a single
/// GraphQL POST for search. Backend and transport errors throw — the pipeline layer owns
/// degradation (house store posture).
/// <para>
/// Score semantics (pinned 2026-07-25 against Weaviate 1.39, cosine distance):
/// dense search reads <c>_additional.distance</c> — cosine distance in [0, 2] where 0 is
/// identical — and maps <c>Score = 1 - distance / 2</c> (identical vector ⇒ 1, equal to
/// Weaviate's <c>certainty</c>); hybrid search reads <c>_additional.score</c>, Weaviate's
/// relative-score-fusion value in [0, 1] returned as a JSON <em>string</em>.
/// <c>TopK</c> becomes <c>limit</c> on both paths. <c>MinScore</c> is applied only to the dense
/// path's mapped similarity; the hybrid path's fused score is ordinal
/// (<see cref="IHybridSearchable.HybridScoreScale"/>) and is never thresholded by it.
/// </para>
/// </summary>
public sealed class WeaviateVectorStore
    : IVectorStore, IHybridSearchable, ICollectionManageable, IChunkLookup, IChunkMetadataCountable, IDisposable
{
    private readonly IWeaviateApi _api;
    private readonly WeaviateOptions _options;
    private readonly HttpClient? _ownedHttpClient;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;
    private volatile bool _modelPropertyReady;
    private volatile bool _modelPropertyExact;

    /// <summary>
    /// Objects per cursor page of <see cref="CountChunksMissingKeyAsync"/>. Internal so the
    /// container tests can prove the count reads past the first page with a handful of chunks.
    /// </summary>
    internal int ScanPageSize { get; set; } = 500;

    public WeaviateVectorStore(WeaviateOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Endpoint is null)
            throw new ArgumentException("WeaviateOptions.Endpoint must be set.", nameof(options));
        _options = options;
        _ownedHttpClient = CreateHttpClient(options);
        _api = new WeaviateApiClient(_ownedHttpClient, new ZeroAlloc.Rest.SystemTextJson.SystemTextJsonSerializer(WeaviateJsonContext.Default.Options));
    }

    /// <summary>Test seam: inject a fake <see cref="IWeaviateApi"/>.</summary>
    internal WeaviateVectorStore(IWeaviateApi api, WeaviateOptions options)
    {
        _api = api;
        _options = options;
    }

    /// <summary>
    /// Creates the configured class (and tenant, when set) if missing. Also invoked lazily
    /// by <see cref="StoreAsync"/> so a forgotten initialization can never let auto-schema
    /// create the class with the wrong <c>document_id</c> tokenization.
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        EnsureInitializedAsync(cancellationToken);

    public async Task StoreAsync(
        IReadOnlyList<EmbeddedChunk> chunks,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.upsert");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", _options.ClassName);
        activity?.SetRagNetTag("ragnet.vectorstore.batch.size", chunks.Count);

        if (chunks.Count == 0)
            return;

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (chunks.Any(c => c.Chunk.Metadata.ContainsKey(ReservedMetadataKeys.EmbeddingModel)))
            await EnsureModelPropertyAsync(cancellationToken).ConfigureAwait(false);

        var objects = new List<WeaviateObject>(chunks.Count);
        foreach (var chunk in chunks)
        {
            objects.Add(new WeaviateObject
            {
                Class = _options.ClassName,
                Id = DeterministicObjectId((string)chunk.Chunk.DocumentId, chunk.Chunk.ChunkIndex),
                Vector = chunk.Embedding.ToArray(),
                Tenant = _options.Tenant,
                Properties = BuildProperties(chunk.Chunk),
            });
        }

        var result = await _api.BatchObjectsAsync(
            new WeaviateBatchObjectsRequest { Objects = objects },
            cancellationToken).ConfigureAwait(false);
        ThrowOnBatchFailures(Unwrap(result, "batch store"));
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (!await CanMatchModelAsync(options, cancellationToken).ConfigureAwait(false))
            return [];

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.search");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", _options.ClassName);

        var query = BuildGetQuery(
            $"nearVector: {{vector: {FormatVector(queryEmbedding.Span)}}}",
            options,
            additionalField: "distance");
        var hits = await RetrievalSpan.TraceAsync(
            _options.ClassName, () => ExecuteGetQueryAsync(query, cancellationToken)).ConfigureAwait(false);
        var results = MapResults(hits, ScoreFromDistance, options.MinScore);
        activity?.SetRagNetTag("ragnet.vectorstore.result.count", results.Count);
        return results;
    }

    /// <summary>
    /// Runs Weaviate's own hybrid query: a BM25 keyword ranking over <paramref name="textQuery"/>
    /// fused with a vector ranking over <paramref name="queryEmbedding"/>, ranked server-side.
    /// </summary>
    /// <remarks>
    /// <b><see cref="SearchOptions.MinScore"/> is not applied on this path.</b> Weaviate's
    /// <c>_additional.score</c> here is the result of its own fusion of the keyword and vector
    /// rankings (<see cref="IHybridSearchable.HybridScoreScale"/> is
    /// <see cref="ScoreScale.OpaqueRanking"/> for exactly this reason) — its magnitude carries no
    /// similarity meaning, so thresholding it like a cosine score would drop or keep results
    /// arbitrarily. <see cref="SearchAsync"/> above still applies <c>MinScore</c>, because there
    /// the score is a converted cosine distance. The retrieval pipeline already avoids this trap
    /// for pipeline callers — it refuses the native hybrid dispatch whenever a <c>MinScore</c> is
    /// set — so the caller who can still see this is one reaching <see cref="HybridSearchAsync"/>
    /// directly.
    /// </remarks>
    public async Task<IReadOnlyList<SearchResult>> HybridSearchAsync(
        string textQuery,
        ReadOnlyMemory<float> queryEmbedding,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        if (!await CanMatchModelAsync(options, cancellationToken).ConfigureAwait(false))
            return [];

        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.search");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", _options.ClassName);
        activity?.SetRagNetTag("ragnet.vectorstore.hybrid", true);

        // properties: ["text"] scopes the BM25 side to the chunk text (the design contract);
        // without it Weaviate would also keyword-score the word-tokenized meta_* properties.
        var query = BuildGetQuery(
            $"hybrid: {{query: {GraphQlString(textQuery)}, vector: {FormatVector(queryEmbedding.Span)}, properties: [\"text\"]}}",
            options,
            additionalField: "score");
        var hits = await RetrievalSpan.TraceAsync(
            _options.ClassName, () => ExecuteGetQueryAsync(query, cancellationToken)).ConfigureAwait(false);

        // MinScore is deliberately not forwarded: this score is Weaviate's own hybrid fusion of a
        // keyword ranking and a vector ranking (IHybridSearchable.HybridScoreScale), so it is
        // ordinal and a similarity-shaped threshold would filter it arbitrarily. SearchAsync above
        // still applies it, where the score is a converted cosine distance.
        var results = MapResults(hits, ScoreFromHybridScore, minScore: 0.0);
        activity?.SetRagNetTag("ragnet.vectorstore.result.count", results.Count);
        return results;
    }

    public Task DeleteByDocumentIdAsync(
        string documentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        return DeleteAsync(documentId, DocumentFilter(documentId), cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteFromChunkIndex => true;

    /// <inheritdoc />
    public Task DeleteByDocumentIdAsync(
        string documentId,
        int fromChunkIndex,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        var where = new WeaviateWhereFilter
        {
            Operator = "And",
            Operands =
            [
                DocumentFilter(documentId),
                new WeaviateWhereFilter { Path = ["chunk_index"], Operator = "GreaterThanEqual", ValueInt = fromChunkIndex },
            ],
        };
        return DeleteAsync(documentId, where, cancellationToken);
    }

    /// <inheritdoc />
    public bool SupportsDeleteChunkIndexRange => true;

    /// <inheritdoc />
    public Task DeleteByDocumentIdAsync(
        string documentId,
        int fromChunkIndex,
        int toChunkIndex,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fromChunkIndex, toChunkIndex);
        var where = new WeaviateWhereFilter
        {
            Operator = "And",
            Operands =
            [
                DocumentFilter(documentId),
                new WeaviateWhereFilter { Path = ["chunk_index"], Operator = "GreaterThanEqual", ValueInt = fromChunkIndex },
                new WeaviateWhereFilter { Path = ["chunk_index"], Operator = "LessThanEqual", ValueInt = toChunkIndex },
            ],
        };
        return DeleteAsync(documentId, where, cancellationToken);
    }

    private static WeaviateWhereFilter DocumentFilter(string documentId) =>
        new() { Path = ["document_id"], Operator = "Equal", ValueText = documentId };

    private async Task DeleteAsync(string documentId, WeaviateWhereFilter where, CancellationToken cancellationToken)
    {
        // Deliberately no first-use initialisation here: a delete has nothing to delete from a
        // collection that does not exist, and provisioning one to satisfy it would be pure waste —
        // on pgvector an inline HNSW build under a write-blocking lock, triggered by a delete (#353).
        using var activity = RagTelemetrySource.ActivitySource.StartActivity("ragnet.vectorstore.delete");
        activity?.SetRagNetTag("ragnet.vector.store", GetType().Name);
        activity?.SetRagNetTag("ragnet.vectorstore.collection", _options.ClassName);

        var request = new WeaviateBatchDeleteRequest
        {
            Match = new WeaviateBatchDeleteMatch
            {
                Class = _options.ClassName,
                Where = where,
            },
        };

        // Weaviate caps every batch delete at results.limit objects (default 10,000) and
        // reports per-call counters in a 200 response — so a partial failure or an over-cap
        // document would otherwise vanish silently. Loop until a pass matches fewer objects
        // than the cap, and throw as soon as any pass reports failures.
        while (true)
        {
            var result = await _api.BatchDeleteAsync(request, _options.Tenant, cancellationToken)
                .ConfigureAwait(false);

            // No class yet: nothing has been stored, so there is nothing to delete (#1210).
            // Weaviate answers 422 for a missing class, and for a malformed filter too, so the
            // class is probed rather than the status trusted.
            if (result.IsFailure
                && result.Error.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity
                && !await CollectionExistsAsync(_options.ClassName, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var counters = Unwrap(result, "batch delete").Results;
            if (counters is null)
                return; // no counters to verify — nothing more actionable

            if (counters.Failed > 0)
            {
                throw new InvalidOperationException(
                    $"Weaviate batch delete for document '{documentId}' failed for " +
                    $"{counters.Failed} of {counters.Matches} matched object(s).");
            }

            // Fewer matches than the cap ⇒ this pass saw the tail of the document. The
            // Successful == 0 guard makes an (unexpected) zero-progress pass terminate
            // instead of looping forever.
            if (counters.Matches < counters.Limit || counters.Successful == 0)
                return;
        }
    }

    public async Task CreateCollectionAsync(
        string name,
        int vectorDimensions,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // Weaviate infers dimensions from the first stored vector (vectorizer: none) — the
        // argument is validated for interface-contract sanity but not sent.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(vectorDimensions);

        var result = await _api.CreateClassAsync(BuildClassSchema(name), cancellationToken)
            .ConfigureAwait(false);
        Unwrap(result, $"create class '{name}'");

        if (_options.Tenant is { } tenant)
            await CreateTenantAsync(name, tenant, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteCollectionAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _api.DeleteClassAsync(name, cancellationToken).ConfigureAwait(false);

        // Dropping the bound class makes "already initialised" false again; without this the next
        // write would target a class that no longer exists (#353).
        if (string.Equals(name, _options.ClassName, StringComparison.Ordinal))
        {
            _initialized = false;
            _modelPropertyReady = false;
            _modelPropertyExact = false;
        }
    }

    public async Task<bool> CollectionExistsAsync(
        string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var result = await _api.GetClassAsync(name, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess)
            return true;
        if (result.Error.StatusCode == System.Net.HttpStatusCode.NotFound)
            return false;
        throw new InvalidOperationException(
            $"Weaviate class probe for '{name}' failed with {FormatHttpError(result.Error)}.");
    }

    public void Dispose()
    {
        _initLock.Dispose();
        _ownedHttpClient?.Dispose();
    }

    /// <summary>
    /// Deterministic object id per <c>(DocumentId, ChunkIndex)</c> so re-storing a chunk
    /// replaces its object instead of duplicating it. Delegates to the shared
    /// <see cref="DeterministicChunkId"/> derivation (also used by the Qdrant sparse store) —
    /// see its PERSISTENT STORAGE CONTRACT; the pinned-value unit test lives in this store's
    /// suite.
    /// </summary>
    internal static Guid DeterministicObjectId(string documentId, int chunkIndex) =>
        DeterministicChunkId.Derive(documentId, chunkIndex);

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
            return;

        // The store is a singleton: without the lock, two concurrent first writes would race
        // the exists-probe and the loser's CreateCollectionAsync would throw a spurious 422.
        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
                return;

            var exists = await CollectionExistsAsync(_options.ClassName, cancellationToken)
                .ConfigureAwait(false);
            if (!exists)
            {
                await CreateCollectionAsync(_options.ClassName, _options.VectorDimensions, cancellationToken)
                    .ConfigureAwait(false);
                _modelPropertyReady = true;
            }
            else if (_options.Tenant is { } tenant)
            {
                // Tenant creation is idempotent (verified against Weaviate 1.39: re-POSTing an
                // existing tenant answers 200), so an existing class can safely gain the tenant.
                await CreateTenantAsync(_options.ClassName, tenant, cancellationToken).ConfigureAwait(false);
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private const string ModelPropertyName = $"meta_{ReservedMetadataKeys.EmbeddingModel}";

    /// <summary>
    /// Gives a class made by an earlier version the property for the embedding model before the first
    /// chunk that carries one is written (#1104). Auto-schema would add it tokenized by word, and
    /// Weaviate cannot change that afterwards, so a filter on one model would also match a model whose
    /// identity shares its words.
    /// </summary>
    private async Task EnsureModelPropertyAsync(CancellationToken cancellationToken)
    {
        if (_modelPropertyReady)
            return;

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_modelPropertyReady)
                return;

            if (!await HasModelPropertyAsync(cancellationToken).ConfigureAwait(false))
            {
                var added = await _api.AddPropertyAsync(_options.ClassName, ModelProperty(), cancellationToken)
                    .ConfigureAwait(false);

                // Another host can have added it since the check, which Weaviate refuses here.
                if (added.IsFailure && !await HasModelPropertyAsync(cancellationToken).ConfigureAwait(false))
                    Unwrap(added, $"add property '{ModelPropertyName}' to class '{_options.ClassName}'");
            }

            _modelPropertyReady = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task<bool> HasModelPropertyAsync(CancellationToken cancellationToken) =>
        await FindModelPropertyAsync(cancellationToken).ConfigureAwait(false) is not null;

    private async Task<WeaviateProperty?> FindModelPropertyAsync(CancellationToken cancellationToken)
    {
        var result = await _api.GetClassAsync(_options.ClassName, cancellationToken).ConfigureAwait(false);
        return Unwrap(result, $"read class '{_options.ClassName}'").Properties?
            .FirstOrDefault(p => string.Equals(p.Name, ModelPropertyName, StringComparison.Ordinal));
    }

    /// <summary>
    /// Checks a search that filters on the embedding model before it runs (#1104). Without the
    /// property no chunk names a model, so nothing can match, and Weaviate would refuse the filter.
    /// </summary>
    /// <returns>Whether a chunk can match the filter.</returns>
    /// <exception cref="InvalidOperationException">
    /// The property compares words instead of the whole identity, so a filter on one model would also
    /// return chunks of another whose identity shares its words.
    /// </exception>
    private async Task<bool> CanMatchModelAsync(SearchOptions options, CancellationToken cancellationToken)
    {
        if (_modelPropertyExact || options.MetadataFilter?.ContainsKey(ReservedMetadataKeys.EmbeddingModel) != true)
            return true;

        if (await FindModelPropertyAsync(cancellationToken).ConfigureAwait(false) is not { } property)
            return false;

        if (property.DataType is not ["text"] || !string.Equals(property.Tokenization, "field", StringComparison.Ordinal))
        {
            throw new ActiveModelFilterException(
                $"Weaviate class '{_options.ClassName}' cannot be filtered on '{ReservedMetadataKeys.EmbeddingModel}': its " +
                $"property '{ModelPropertyName}' has type '{string.Join(", ", property.DataType)}' and tokenization " +
                $"'{property.Tokenization}', not 'text' and 'field', so a filter on one model can match another. Weaviate " +
                "cannot change that on an existing property; recreate the class and re-ingest.");
        }

        _modelPropertyExact = true;
        return true;
    }

    private static WeaviateProperty ModelProperty() =>
        new() { Name = ModelPropertyName, DataType = ["text"], Tokenization = "field" };

    private async Task CreateTenantAsync(string className, string tenant, CancellationToken cancellationToken)
    {
        var result = await _api.CreateTenantsAsync(
            className,
            [new WeaviateTenant { Name = tenant }],
            cancellationToken).ConfigureAwait(false);
        Unwrap(result, $"create tenant '{tenant}' on class '{className}'");
    }

    private WeaviateClass BuildClassSchema(string name) => new()
    {
        Class = name,
        Vectorizer = "none",
        VectorIndexConfig = new WeaviateVectorIndexConfig { Distance = "cosine" },
        Properties =
        [
            // "field" tokenization: Equal filters must match the whole document id, not its
            // word tokens (word tokenization would let "doc-1" match a filter for "doc-2"'s
            // shared "doc" token during delete-by-document).
            new WeaviateProperty { Name = "document_id", DataType = ["text"], Tokenization = "field" },
            new WeaviateProperty { Name = "chunk_index", DataType = ["int"] },
            new WeaviateProperty { Name = "text", DataType = ["text"] },
            // Serialized copy of the chunk metadata for lossless round-tripping (GraphQL
            // cannot select unknown auto-schema properties back); the per-key meta_* copies
            // written by StoreAsync exist purely for server-side where filtering.
            new WeaviateProperty { Name = "metadata_json", DataType = ["text"], Tokenization = "field" },
            ModelProperty(),
        ],
        MultiTenancyConfig = _options.Tenant is null ? null : new WeaviateMultiTenancyConfig { Enabled = true },
    };

    private static IDictionary<string, object?> BuildProperties(TextChunk chunk)
    {
        var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["document_id"] = (string)chunk.DocumentId,
            ["chunk_index"] = chunk.ChunkIndex,
            ["text"] = chunk.Text,
            ["metadata_json"] = MetadataSerializer.SerializeMetadata(chunk.Metadata),
        };

        // Metadata keys become meta_-prefixed properties via Weaviate auto-schema (enabled by
        // default — verified: new properties are accepted without any env toggle), making them
        // server-side filterable like Qdrant's meta_ payload fields. Values keep their type:
        // numbers infer as `number`, booleans as `boolean`; dates ride as sentinel-prefixed
        // ISO strings (auto-schema would otherwise infer plain `text` and lose the kind).
        // NOTE for classes written before values carried types: their meta_* properties are
        // all `text`, so storing a number/boolean under the same key now fails loudly in the
        // batch response — recreate the class (re-ingesting) to type such keys.
        foreach (var kvp in chunk.Metadata)
            properties[$"meta_{kvp.Key}"] = ToPropertyValue(kvp.Value);

        return properties;
    }

    /// <summary>The <c>meta_*</c> property value for one metadata value, keeping its type.</summary>
    private static object? ToPropertyValue(MetadataValue value) => value.Kind switch
    {
        MetadataValueKind.Number => value.NumberValue,
        MetadataValueKind.Boolean => value.BooleanValue,
        MetadataValueKind.DateTimeOffset => MetadataDateFormat.EncodeSentinel(value.DateTimeOffsetValue),
        _ => value.StringValue,
    };

    private async Task<JsonElement> ExecuteGetQueryAsync(string query, CancellationToken cancellationToken)
    {
        var result = await _api.QueryAsync(new WeaviateGraphQlRequest(query), cancellationToken)
            .ConfigureAwait(false);
        if (result.IsFailure)
        {
            // The realistic non-2xx here is a fresh backend: a Weaviate instance whose
            // schema contains no classes at all rejects EVERY GraphQL request with HTTP 422
            // ("no graphql provider present") — searching before initializing/ingesting.
            throw new InvalidOperationException(
                $"Weaviate GraphQL query against class '{_options.ClassName}' failed with " +
                $"{FormatHttpError(result.Error)}. A Weaviate instance with no classes rejects " +
                "all GraphQL queries — is the store initialized and has anything been ingested?");
        }

        var response = result.Value;

        if (response.Errors is { Count: > 0 } errors)
        {
            var messages = new string[errors.Count];
            for (var i = 0; i < errors.Count; i++)
                messages[i] = errors[i].Message ?? "unknown error";
            throw new InvalidOperationException(
                $"Weaviate GraphQL query failed: {string.Join("; ", messages)}");
        }

        // The Get payload is keyed by class name (data.Get.{Class}); anything but an array
        // there (missing key, JSON null) means no hits.
        if (response.Data.ValueKind == JsonValueKind.Object
            && response.Data.TryGetProperty("Get", out var get)
            && get.ValueKind == JsonValueKind.Object
            && get.TryGetProperty(_options.ClassName, out var hits)
            && hits.ValueKind == JsonValueKind.Array)
        {
            return hits;
        }

        return default;
    }

    private static IReadOnlyList<SearchResult> MapResults(
        JsonElement hits,
        Func<JsonElement, double> scoreSelector,
        double minScore)
    {
        if (hits.ValueKind != JsonValueKind.Array)
            return [];

        var results = new List<SearchResult>(hits.GetArrayLength());
        foreach (var hit in hits.EnumerateArray())
        {
            var score = scoreSelector(hit.GetProperty("_additional"));
            if (score < minScore)
                continue;

            var documentId = hit.GetProperty("document_id").GetString()!;
            var chunkIndex = hit.GetProperty("chunk_index").GetInt32();
            results.Add(new SearchResult
            {
                Chunk = new TextChunk
                {
                    Text = hit.GetProperty("text").GetString() ?? string.Empty,
                    DocumentId = new DocumentId(documentId),
                    ChunkIndex = chunkIndex,
                    Metadata = MetadataSerializer.DeserializeMetadataOrThrow(
                        hit.GetProperty("metadata_json").GetString(),
                        $"Weaviate object {DeterministicObjectId(documentId, chunkIndex)} " +
                        $"(document '{documentId}', chunk {chunkIndex}), metadata_json property"),
                },
                Score = score,
            });
        }

        return results;
    }

    /// <summary>Cosine distance (0 identical … 2 opposite) → similarity in [0, 1].</summary>
    private static double ScoreFromDistance(JsonElement additional) =>
        1.0 - (additional.GetProperty("distance").GetDouble() / 2.0);

    /// <summary>Hybrid fusion score in [0, 1]; Weaviate returns it as a JSON string.</summary>
    private static double ScoreFromHybridScore(JsonElement additional)
    {
        var score = additional.GetProperty("score");
        return score.ValueKind == JsonValueKind.String
            ? double.Parse(score.GetString()!, CultureInfo.InvariantCulture)
            : score.GetDouble();
    }

    /// <summary>
    /// Returns the chunks for the given keys, in one GraphQL <c>Get</c>. Missing keys are simply
    /// absent (#318).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A fourth mechanism again.</b> PgVector zips the pairs in SQL, Qdrant filters on payload
    /// because its ids are random, Redis reads the key directly because the key is the identity.
    /// Weaviate has object UUIDs this store never derives from the chunk, so the identity lives in
    /// properties and the lookup is a <c>where</c> — but unlike search there is no vector, no
    /// hybrid argument and no <c>_additional</c> to select, so it cannot reuse
    /// <see cref="BuildGetQuery"/>.
    /// </para>
    /// <para>
    /// <b>The pairs are matched as pairs.</b> Each key becomes an <c>And</c> of
    /// <c>document_id</c> and <c>chunk_index</c>, and those are <c>Or</c>-composed. Filtering the
    /// two properties independently would return another document's chunk at the same index.
    /// </para>
    /// <para>
    /// <b><c>document_id</c> is <c>field</c>-tokenized</b>, which the class schema sets so an
    /// <c>Equal</c> matches the whole id rather than its word tokens — the same reason
    /// delete-by-document needs it. A word-tokenized property would let <c>doc-1</c> match a filter
    /// for <c>doc-2</c> through their shared <c>doc</c> token.
    /// </para>
    /// <para>
    /// <b>Negative chunk indices are ordinary.</b> <c>chunk_index</c> is a Weaviate <c>int</c> and
    /// the condition is <c>Equal</c>, so <c>-(i + 1)</c> — what
    /// <c>GraphEntityExtractionBehavior</c> assigns to synthetic entity and relationship chunks —
    /// matches like any other value.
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

        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        var hits = await ExecuteGetQueryAsync(BuildLookupQuery(keys), cancellationToken)
            .ConfigureAwait(false);

        if (hits.ValueKind != JsonValueKind.Array)
            return [];

        var chunks = new List<TextChunk>(keys.Count);
        foreach (var hit in hits.EnumerateArray())
            chunks.Add(ReadChunk(hit));

        return chunks;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>A scan, not a query.</b> Weaviate cannot select objects that lack a property unless the
    /// class was created with <c>indexNullState</c>, which this store does not set and which cannot
    /// be added to an existing class. So this pages through every object of the class with
    /// Weaviate's cursor, <c>after</c> the last object id read, and counts each chunk's
    /// <c>metadata_json</c> locally with <see cref="MetadataFilterMatcher.Matches"/>. It is exact
    /// and works on every existing class; it costs one pass over the class (#1162).
    /// </para>
    /// <para>
    /// It does not initialise: before the class exists the count is zero and nothing is created.
    /// </para>
    /// </remarks>
    public async Task<long> CountChunksMissingKeyAsync(
        string key,
        IDictionary<string, MetadataValue>? filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        if (!await CollectionExistsAsync(_options.ClassName, cancellationToken).ConfigureAwait(false))
            return 0;

        return await ChunkMetadataScan.CountMissingKeyAsync(ScanChunksAsync(cancellationToken), key, filter, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Every chunk of the class, one cursor page at a time.</summary>
    /// <param name="cancellationToken">Cancels the scan.</param>
    /// <returns>The chunks, in object id order.</returns>
    private async IAsyncEnumerable<TextChunk> ScanChunksAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? after = null;
        while (true)
        {
            var hits = await ExecuteGetQueryAsync(BuildScanQuery(after), cancellationToken).ConfigureAwait(false);
            if (hits.ValueKind != JsonValueKind.Array)
                yield break;

            var read = 0;
            foreach (var hit in hits.EnumerateArray())
            {
                read++;
                after = hit.GetProperty("_additional").GetProperty("id").GetString();
                yield return ReadChunk(hit);
            }

            // Only an empty page ends the scan: limit is an upper bound, so a short page is not
            // proof that the class has no more objects.
            if (read == 0)
                yield break;
        }
    }

    /// <summary>
    /// The <c>Get</c> query for one cursor page: no search argument and no <c>where</c>, which the
    /// cursor does not allow, and the object id under <c>_additional</c> for the next page.
    /// </summary>
    /// <param name="after">The last object id of the previous page; <see langword="null"/> for the first.</param>
    /// <returns>The GraphQL query.</returns>
    private string BuildScanQuery(string? after)
    {
        var sb = new StringBuilder(160);
        sb.Append("{ Get { ").Append(_options.ClassName).Append('(');
        if (_options.Tenant is { } tenant)
            sb.Append("tenant: ").Append(GraphQlString(tenant)).Append(", ");
        sb.Append("limit: ").Append(ScanPageSize.ToString(CultureInfo.InvariantCulture));
        if (after is not null)
            sb.Append(", after: ").Append(GraphQlString(after));
        sb.Append(") { document_id chunk_index metadata_json _additional { id } } } }");
        return sb.ToString();
    }

    /// <summary>
    /// Materialises a chunk from one object. Shared by the keyed lookup and the count's scan, so the
    /// two cannot drift on what a stored chunk is. The scan selects no <c>text</c>, which then reads
    /// as empty.
    /// </summary>
    /// <param name="hit">One object of a <c>Get</c> result.</param>
    /// <returns>The chunk it encodes.</returns>
    private static TextChunk ReadChunk(JsonElement hit)
    {
        var documentId = hit.GetProperty("document_id").GetString()!;
        var chunkIndex = hit.GetProperty("chunk_index").GetInt32();
        return new TextChunk
        {
            Text = hit.TryGetProperty("text", out var text) ? text.GetString() ?? string.Empty : string.Empty,
            DocumentId = new DocumentId(documentId),
            ChunkIndex = chunkIndex,
            Metadata = MetadataSerializer.DeserializeMetadataOrThrow(
                hit.GetProperty("metadata_json").GetString(),
                $"Weaviate object {DeterministicObjectId(documentId, chunkIndex)} " +
                $"(document '{documentId}', chunk {chunkIndex}), metadata_json property"),
        };
    }

    /// <summary>
    /// The <c>Get</c> query for a keyed lookup: a <c>where</c> of Or-composed And pairs, no search
    /// argument, and no <c>_additional</c> because there is no score to read.
    /// </summary>
    /// <param name="keys">The identities to match.</param>
    /// <returns>The GraphQL query.</returns>
    private string BuildLookupQuery(IReadOnlyList<ChunkKey> keys)
    {
        var sb = new StringBuilder(256);
        sb.Append("{ Get { ").Append(_options.ClassName).Append('(');
        if (_options.Tenant is { } tenant)
            sb.Append("tenant: ").Append(GraphQlString(tenant)).Append(", ");

        // At most one object can match each key, so the key count is the limit.
        sb.Append("limit: ").Append(keys.Count.ToString(CultureInfo.InvariantCulture));
        sb.Append(", where: {operator: Or, operands: [");

        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0)
                sb.Append(", ");

            sb.Append("{operator: And, operands: [")
              .Append("{path: [\"document_id\"], operator: Equal, valueText: ")
              .Append(GraphQlString(keys[i].DocumentId))
              .Append("}, {path: [\"chunk_index\"], operator: Equal, valueInt: ")
              .Append(keys[i].ChunkIndex.ToString(CultureInfo.InvariantCulture))
              .Append("}]}");
        }

        sb.Append("]}) { text document_id chunk_index metadata_json } } }");
        return sb.ToString();
    }

    private string BuildGetQuery(string searchArgument, SearchOptions options, string additionalField)
    {
        var sb = new StringBuilder(256);
        sb.Append("{ Get { ").Append(_options.ClassName).Append('(');
        if (_options.Tenant is { } tenant)
            sb.Append("tenant: ").Append(GraphQlString(tenant)).Append(", ");
        sb.Append(searchArgument);
        sb.Append(", limit: ").Append(options.TopK.ToString(CultureInfo.InvariantCulture));
        if (BuildWhereArgument(options.MetadataFilter) is { } where)
            sb.Append(", where: ").Append(where);
        sb.Append(") { text document_id chunk_index metadata_json _additional { ")
          .Append(additionalField)
          .Append(" } } } }");
        return sb.ToString();
    }

    /// <summary>
    /// Typed Equal conditions per filter pair: <c>valueNumber</c> for numbers,
    /// <c>valueBoolean</c> for booleans, <c>valueText</c> for strings and (sentinel-encoded)
    /// dates — matching exactly how <see cref="ToPropertyValue"/> stored them. Metadata stored
    /// before values carried types is all text, so non-string filters do not match it until
    /// re-ingested.
    /// </summary>
    private static string? BuildWhereArgument(IDictionary<string, MetadataValue>? metadataFilter)
    {
        if (metadataFilter is not { Count: > 0 })
            return null;

        var sb = new StringBuilder(64);
        if (metadataFilter.Count > 1)
            sb.Append("{operator: And, operands: [");

        var first = true;
        foreach (var kvp in metadataFilter)
        {
            if (!first)
                sb.Append(", ");
            first = false;
            sb.Append("{path: [").Append(GraphQlString($"meta_{kvp.Key}"))
              .Append("], operator: Equal, ").Append(WhereValueArgument(kvp.Value))
              .Append('}');
        }

        if (metadataFilter.Count > 1)
            sb.Append("]}");
        return sb.ToString();
    }

    private static string WhereValueArgument(MetadataValue value) => value.Kind switch
    {
        MetadataValueKind.Number => "valueNumber: " + value.NumberValue.ToString(CultureInfo.InvariantCulture),
        MetadataValueKind.Boolean => "valueBoolean: " + (value.BooleanValue ? "true" : "false"),
        MetadataValueKind.DateTimeOffset => "valueText: " + GraphQlString(MetadataDateFormat.EncodeSentinel(value.DateTimeOffsetValue)),
        _ => "valueText: " + GraphQlString(value.StringValue),
    };

    /// <summary>
    /// Vector literal for an inlined GraphQL query (variables are unsupported — see
    /// <see cref="WeaviateGraphQlRequest"/>).
    /// </summary>
    private static string FormatVector(ReadOnlySpan<float> vector)
    {
        var sb = new StringBuilder(vector.Length * 12);
        sb.Append('[');
        for (var i = 0; i < vector.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");
            sb.Append(vector[i].ToString(CultureInfo.InvariantCulture));
        }

        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// Quoted, escaped GraphQL string literal. GraphQL string escaping is a subset of JSON
    /// string escaping, so JSON encoding produces a valid literal.
    /// </summary>
    private static string GraphQlString(string value) =>
        $"\"{JsonEncodedText.Encode(value)}\"";

    private static void ThrowOnBatchFailures(IReadOnlyList<WeaviateBatchObjectResult> items)
    {
        List<string>? failures = null;
        foreach (var item in items)
        {
            if (!string.Equals(item.Result?.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
                continue;

            failures ??= [];
            var errors = item.Result?.Errors?.Error;
            if (errors is { Count: > 0 })
            {
                foreach (var error in errors)
                    failures.Add(error.Message ?? "unknown error");
            }
            else
            {
                failures.Add("unknown error");
            }
        }

        if (failures is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Weaviate batch store failed for {failures.Count} object(s): {string.Join("; ", failures)}");
        }
    }

    private static T Unwrap<T>(Result<T, HttpError> result, string operation)
    {
        if (result.IsFailure)
        {
            throw new InvalidOperationException(
                $"Weaviate {operation} failed with {FormatHttpError(result.Error)}.");
        }

        return result.Value;
    }

    /// <summary>
    /// ZeroAlloc.Rest's failure path discards the response body, so <c>Error.Message</c> is
    /// frequently empty — omit the tail instead of ending the message in a dangling colon.
    /// </summary>
    private static string FormatHttpError(HttpError error) =>
        string.IsNullOrEmpty(error.Message)
            ? $"HTTP {(int)error.StatusCode}"
            : $"HTTP {(int)error.StatusCode}: {error.Message}";

    private static HttpClient CreateHttpClient(WeaviateOptions options)
    {
        // Same transient-fault posture as the DI-registered ZeroAlloc.Rest providers
        // (AddStandardResilienceHandler): retry on 5xx/408/timeouts. Safe for our POSTs —
        // deterministic object ids make every write idempotent.
        var pipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new HttpRetryStrategyOptions())
            .Build();
        var handler = new ResilienceHandler(pipeline)
        {
            // Finite pooled-connection lifetime so this singleton's long-lived HttpClient
            // still observes DNS changes (the IHttpClientFactory rotation equivalent).
            InnerHandler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) },
        };
        var client = new HttpClient(handler) { BaseAddress = options.Endpoint };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(options.ApiKey))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        return client;
    }
}
