using Npgsql;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;
// Pgvector ships its own SparseVector (the wire representation); the Rag.NET contract type keeps
// the plain name and the pgvector one is addressed through an alias.
using PgSparseVector = Pgvector.SparseVector;
using SparseVector = Rag.NET.Models.SparseVector;

namespace Rag.NET.PgVector;

/// <summary>
/// Sparse-capable <see cref="PgVectorStore"/>: serves <see cref="ISparseSearchable"/> through a
/// nullable <c>sparse_embedding sparsevec(N)</c> column on the same <c>rag_chunks</c> rows that
/// hold the dense vectors, searched server-side with pgvector's <c>&lt;#&gt;</c> inner-product
/// operator over an HNSW index.
/// <para>
/// This is a separate type (registered by <c>UsePgVector(..., enableSparseVectors: true)</c>)
/// rather than a flag on <see cref="PgVectorStore"/> so the pipelines' capability probe
/// (<c>store is ISparseSearchable</c>) stays honest — a dense-only store must never advertise
/// the capability, or <c>SparseEmbeddingBehavior</c> computes SPLADE vectors that nothing can
/// store.
/// </para>
/// <para>
/// <b>No ordering contract.</b> Sparse vectors live in their own column and the dense upsert's
/// <c>DO UPDATE SET</c> list deliberately excludes it, so — unlike Pinecone, where a whole
/// record is replaced — calling <see cref="PgVectorStore.StoreAsync"/> after
/// <see cref="StoreSparseAsync"/> for the same chunk does <i>not</i> drop its sparse vector.
/// Either order works.
/// </para>
/// <para>
/// <b><see cref="PgVectorStore.CreateCollectionAsync"/> is inherited unchanged, and is
/// sparse-blind.</b> The table it creates has no <c>sparse_embedding</c> column and no sparse
/// index, so nothing sparse can be written to or read from a collection. That is a documented
/// sharp edge rather than a bug, because collections on this store are already disconnected from
/// the read/write path: <see cref="StoreSparseAsync"/> and <see cref="SearchSparseAsync"/>
/// hardcode <c>rag_chunks</c>, exactly as the inherited dense <see cref="PgVectorStore.StoreAsync"/>
/// and <see cref="PgVectorStore.SearchAsync"/> do. <see cref="ICollectionManageable"/> here is a
/// schema-management facility for tables the store itself never queries; wiring sparse columns into
/// it would imply a routing that does not exist.
/// </para>
/// </summary>
public sealed class PgVectorSparseVectorStore : PgVectorStore, ISparseSearchable
{
    /// <summary>
    /// BERT's WordPiece vocabulary size, which every SPLADE checkpoint in common use inherits.
    /// Sparse term ids are vocabulary indices, so this is the <c>sparsevec</c> column's dimension.
    /// </summary>
    public const int DefaultSparseVocabularySize = 30522;

    private const string SparseColumn = "sparse_embedding";
    private const string SparseIndexName = "idx_rag_chunks_sparse";

    /// <summary>First pgvector release that defines the <c>sparsevec</c> type.</summary>
    private const int MinimumSparseMajor = 0;
    private const int MinimumSparseMinor = 7;

    /// <summary>
    /// pgvector refuses to index a <c>sparsevec</c> with more non-zero elements than this
    /// ("sparsevec cannot have more than 1000 non-zero elements for hnsw index"). Measured
    /// against pgvector 0.8.2; the unindexed column itself allows up to 16,000.
    /// </summary>
    private const int SparseHnswNonZeroLimit = 1000;

    private const string StoreSparseSql = """
        UPDATE rag_chunks SET sparse_embedding = $1
        WHERE document_id = $2 AND chunk_index = $3
        """;

    private const string DeleteSparseSql = """
        UPDATE rag_chunks SET sparse_embedding = NULL
        WHERE document_id = $1 AND chunk_index BETWEEN $2 AND $3 AND sparse_embedding IS NOT NULL
        """;

    private readonly int _sparseVocabularySize;

    /// <param name="connectionString">PostgreSQL connection string.</param>
    /// <param name="vectorDimensions">Dense embedding dimensions.</param>
    /// <param name="sparseVocabularySize">
    /// Dimension of the <c>sparsevec</c> column: the sparse encoder's vocabulary size, which must
    /// be strictly greater than every term id it emits. Defaults to
    /// <see cref="DefaultSparseVocabularySize"/>. A term id at or above this value is rejected by
    /// PostgreSQL with <c>ERROR: sparsevec index out of bounds</c>, which names neither the column
    /// nor this option — no gate guards it because a SPLADE encoder emits ids below its own
    /// vocabulary size by construction.
    /// </param>
    public PgVectorSparseVectorStore(
        string connectionString,
        int vectorDimensions = 1536,
        int sparseVocabularySize = DefaultSparseVocabularySize)
        : base(connectionString, vectorDimensions)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sparseVocabularySize, 1);
        _sparseVocabularySize = sparseVocabularySize;
    }

    /// <summary>
    /// Creates everything <see cref="PgVectorStore.InitializeAsync"/> does, then adds the
    /// <c>sparse_embedding</c> column and its HNSW index. Safe to call repeatedly.
    /// </summary>
    /// <remarks>
    /// The column hangs off the table the base method creates, so <c>base.InitializeAsync</c>
    /// runs first. The index uses <c>sparsevec_ip_ops</c> because SPLADE similarity is a dot
    /// product — matching the <c>&lt;#&gt;</c> operator <see cref="SearchSparseAsync"/> orders
    /// by. All the HNSW caveats documented on <see cref="PgVectorStore.InitializeAsync"/> apply
    /// here too.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The server's pgvector predates 0.7.0 and has no <c>sparsevec</c> type, or the table
    /// already carries a <c>sparse_embedding</c> column of a different dimension.
    /// </exception>
    public override async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await base.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            await EnsureSparseVectorsSupportedAsync(conn, cancellationToken).ConfigureAwait(false);
            await EnsureSparseColumnDimensionAsync(conn, cancellationToken).ConfigureAwait(false);

            await ExecuteNonQueryAsync(
                conn,
                $"ALTER TABLE rag_chunks ADD COLUMN IF NOT EXISTS {SparseColumn} sparsevec({_sparseVocabularySize})",
                cancellationToken).ConfigureAwait(false);

            await ExecuteNonQueryAsync(
                conn,
                $"CREATE INDEX IF NOT EXISTS {SparseIndexName} ON rag_chunks " +
                $"USING hnsw ({SparseColumn} sparsevec_ip_ops)",
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fails fast when the extension cannot host a <c>sparsevec</c> column, naming the installed
    /// version and the upgrade path — rather than letting the <c>ALTER TABLE</c> below surface
    /// PostgreSQL's context-free "type sparsevec does not exist".
    /// </summary>
    /// <remarks>
    /// An unreadable version fails the gate too, unlike
    /// <see cref="PgVectorStore.SupportsIterativeScan"/>, which treats it as "feature absent" and
    /// carries on. The asymmetry is deliberate: losing iterative scanning still leaves a working
    /// search, whereas proceeding here just moves the same failure one statement later with less
    /// information attached.
    /// </remarks>
    private static async Task EnsureSparseVectorsSupportedAsync(
        NpgsqlConnection conn,
        CancellationToken cancellationToken)
    {
        var version = await ReadExtensionVersionAsync(conn, cancellationToken).ConfigureAwait(false);
        if (SupportsSparseVectors(version))
            return;

        throw new InvalidOperationException(
            $"pgvector '{version ?? "(not installed)"}' cannot host sparse vectors: the sparsevec type " +
            $"arrived in {MinimumSparseMajor}.{MinimumSparseMinor}.0, and PgVectorSparseVectorStore " +
            "stores SPLADE weights in a sparsevec column. Install pgvector " +
            $"{MinimumSparseMajor}.{MinimumSparseMinor}.0 or later on the server and run " +
            "'ALTER EXTENSION vector UPDATE' against this database, or register the dense-only " +
            "store with UsePgVector(..., enableSparseVectors: false).");
    }

    /// <summary>
    /// True when <paramref name="extensionVersion"/> is a pgvector version that defines the
    /// <c>sparsevec</c> type (0.7.0 and above). An absent or unreadable version reads as
    /// unsupported.
    /// </summary>
    internal static bool SupportsSparseVectors(string? extensionVersion) =>
        AtLeastVersion(extensionVersion, MinimumSparseMajor, MinimumSparseMinor);

    /// <summary>
    /// Fails fast when the table already carries a <c>sparse_embedding</c> column declared at a
    /// different dimension than <c>sparseVocabularySize</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>ADD COLUMN IF NOT EXISTS</c> matches on the column <i>name</i> only: against an
    /// existing <c>sparsevec(100)</c> it emits a NOTICE, leaves the dimension alone, and reports
    /// success — and the <c>CREATE INDEX IF NOT EXISTS</c> after it then no-ops for the same
    /// reason. Initialization would therefore complete cleanly while every subsequent write
    /// failed with "expected 100 dimensions, not 30522" and every read with "different sparsevec
    /// dimensions 100 and 30522". Both of those are <i>swallowed</i> upstream —
    /// <c>StorageBehavior</c> logs and continues so ingestion survives a sparse-side fault, and
    /// <c>EnsembleBehavior</c> degrades to the dense results — so the visible outcome is
    /// successful ingestion, successful retrieval, and permanently dense-only quality behind one
    /// log line. That is strictly harder to diagnose than the raw error the version gate above
    /// exists to prevent, which is why this probe is not optional.
    /// </para>
    /// <para>
    /// This is one of four instances in this store of "IF NOT EXISTS matches on name, not shape" —
    /// see <c>EnsureChunkKeyIndexAsync</c>, <c>ValidateCollectionNameLength</c> and
    /// <c>EnsureEmbeddingColumnDimensionAsync</c>, which gates the dense <c>CREATE TABLE</c> with
    /// a copy of the <c>atttypmod</c> lookup below. The probe runs
    /// <b>before</b> the <c>ADD COLUMN</c>, and an absent column (no row) is the ordinary
    /// first-run path, not a failure. <c>to_regclass</c> rather than <c>::regclass</c> so a
    /// missing table yields NULL instead of throwing, matching
    /// <c>UniqueChunkKeyIndexExistsAsync</c>.
    /// </para>
    /// </remarks>
    private async Task EnsureSparseColumnDimensionAsync(
        NpgsqlConnection conn,
        CancellationToken cancellationToken)
    {
        var cmd = new NpgsqlCommand(
            $"""
            SELECT a.atttypmod
            FROM pg_attribute a
            WHERE a.attrelid = to_regclass('rag_chunks') AND a.attname = '{SparseColumn}'
              AND NOT a.attisdropped
            """, conn);

        await using (cmd.ConfigureAwait(false))
        {
            var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (result is not int existingDimension || existingDimension == _sparseVocabularySize)
                return; // no column yet (the first-run path), or it already matches

            throw new InvalidOperationException(
                $"Table rag_chunks already has a '{SparseColumn}' column of sparsevec({existingDimension}), " +
                $"but this store is configured for sparsevec({_sparseVocabularySize}). ALTER TABLE ... " +
                "ADD COLUMN IF NOT EXISTS matches on the column name alone, so it would leave the " +
                $"existing dimension in place and report success — after which every sparse write and " +
                "read would fail on the dimension mismatch, and the pipeline would swallow both and " +
                "degrade silently to dense-only. Either construct the store with " +
                $"sparseVocabularySize: {existingDimension} to match the column, or run " +
                $"'ALTER TABLE rag_chunks DROP COLUMN {SparseColumn}', initialize again, and re-ingest the " +
                "affected documents. Dropping the column discards every sparse vector already stored, and " +
                "re-ingestion is what recomputes them — ReindexStaleAsync will not, because it only visits " +
                "documents whose embedding model or dimension changed and dropping the column changes neither.");
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Updates the existing row for each <c>(document_id, chunk_index)</c> — the unique key makes
    /// that at most one row — so the chunk's dense vector, text and metadata are untouched.
    /// Chunks whose sparse vector has no terms are skipped, per the interface contract.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// A sparse vector carries more than <see cref="SparseHnswNonZeroLimit"/> non-zero terms, so
    /// the HNSW index would reject it. Nothing is written: the whole batch is validated before
    /// the connection is opened.
    /// </exception>
    public async Task StoreSparseAsync(
        IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);

        var updates = BuildSparseUpdates(items);
        if (updates.Length == 0)
            return;

        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            foreach (var (documentId, chunkIndex, vector) in updates)
            {
                var cmd = new NpgsqlCommand(StoreSparseSql, conn);
                await using (cmd.ConfigureAwait(false))
                {
                    // Positional parameters bind in Add order ($1 vector, $2 document id,
                    // $3 chunk index). A mismatch here is silent.
                    cmd.Parameters.AddWithValue(vector);
                    cmd.Parameters.AddWithValue(documentId);
                    cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = chunkIndex });

                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <inheritdoc />
    public bool SupportsDeleteSparseVectors => true;

    /// <inheritdoc />
    /// <remarks>
    /// Sets <c>sparse_embedding</c> to <c>NULL</c> on the range's rows and keeps the rows: a chunk
    /// stored here always has its dense columns too, because <see cref="StoreSparseAsync"/> only
    /// updates rows the dense upsert wrote. A no-op before <see cref="InitializeAsync"/>: with no
    /// table, or no sparse column, there is nothing to clear.
    /// </remarks>
    public async Task DeleteSparseVectorsAsync(
        string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documentId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fromChunkIndex, toChunkIndex);

        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            var cmd = new NpgsqlCommand(DeleteSparseSql, conn);
            await using (cmd.ConfigureAwait(false))
            {
                cmd.Parameters.AddWithValue(documentId);
                cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = fromChunkIndex });
                cmd.Parameters.Add(new NpgsqlParameter<int> { TypedValue = toChunkIndex });

                try
                {
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (PostgresException ex) when (
                    string.Equals(ex.SqlState, PostgresErrorCodes.UndefinedTable, StringComparison.Ordinal)
                    || string.Equals(ex.SqlState, PostgresErrorCodes.UndefinedColumn, StringComparison.Ordinal))
                {
                    // Not initialised: no table, or a dense-only table without the sparse column.
                }
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Scores are the <b>raw dot product</b> of matching term weights, as
    /// <see cref="ISparseSearchable"/> specifies — unbounded above and <i>not</i> comparable to
    /// the cosine similarities <see cref="PgVectorStore.SearchAsync"/> returns.
    /// <see cref="SearchOptions.MinScore"/> therefore means something different here than it does
    /// on the dense path: the same option name, two scales.
    /// </para>
    /// <para>
    /// Chunks sharing no term with the query are <b>absent</b> rather than present with score 0,
    /// mirroring the in-memory reference implementation, which only ever scores chunks sharing at
    /// least one term. Every SPLADE weight is &gt; 0, so "score &gt; 0" is exactly "shares at
    /// least one term".
    /// </para>
    /// <para>
    /// Like the dense path, <see cref="SearchOptions.MinScore"/> and
    /// <see cref="SearchOptions.MetadataFilter"/> are applied <i>after</i> the HNSW index has
    /// picked its candidates, so a selective filter could discard all of them and return nothing.
    /// This method therefore sets <c>hnsw.iterative_scan = relaxed_order</c> for the query, the
    /// same treatment (and the same pgvector 0.8 requirement)
    /// <see cref="PgVectorStore.SearchAsync"/> documents in full — including the ordering that
    /// mode relaxes in exchange, which the shared read path re-imposes: results come back in
    /// descending score order regardless of the iterative-scan mode in force.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<SearchResult>> SearchSparseAsync(
        SparseVector query,
        SearchOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (query.Count == 0)
            return [];

        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            // Core, not the dense wrapper: the sparse index exists regardless of how wide the
            // dense column is, so the dense HNSW dimension guard must not gate it.
            await ApplyIterativeScanCoreAsync(conn, cancellationToken).ConfigureAwait(false);

            var hasFilter = options.MetadataFilter is { Count: > 0 };
            var cmd = new NpgsqlCommand(SearchSparseSql(hasFilter), conn);
            await using (cmd.ConfigureAwait(false))
            {
                AddSparseSearchParameters(cmd, ToPgSparseVector(query), options, hasFilter);
                return await RetrievalSpan.TraceAsync(
                    TableName, () => ReadSearchResultsAsync(cmd, cancellationToken)).ConfigureAwait(false);
            }
        }
    }

    /// <remarks>
    /// <c>&lt;#&gt;</c> returns the <b>negative</b> inner product, so the selected score negates
    /// it — but the <c>ORDER BY</c> deliberately does not. Ordering by the raw operator ascending
    /// (most negative first) is both the correct ranking and the only form pgvector can answer
    /// from the HNSW index; ordering by the negated expression silently falls back to a scan.
    /// </remarks>
    private static string SearchSparseSql(bool hasFilter)
    {
        var sql = $"""
            SELECT document_id, chunk_index, text, metadata,
                   -({SparseColumn} <#> $1) AS score
            FROM rag_chunks
            WHERE {SparseColumn} IS NOT NULL
              AND -({SparseColumn} <#> $1) > 0
              AND -({SparseColumn} <#> $1) >= $2
            """;

        if (hasFilter)
        {
            sql += "\n  AND metadata @> $4::jsonb";
        }

        return sql + $"\nORDER BY {SparseColumn} <#> $1\nLIMIT $3";
    }

    // Positional parameters are bound in Add order ($1 sparse vector, $2 MinScore, $3 TopK,
    // $4 filter), matching SearchSparseSql. A mismatch here is silent, so it stays in one place.
    private static void AddSparseSearchParameters(
        NpgsqlCommand cmd,
        PgSparseVector query,
        SearchOptions options,
        bool hasFilter)
    {
        cmd.Parameters.AddWithValue(query);
        cmd.Parameters.AddWithValue(options.MinScore);
        cmd.Parameters.AddWithValue(options.TopK);

        if (hasFilter)
        {
            cmd.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Jsonb,
                MetadataSerializer.SerializeMetadata(options.MetadataFilter!));
        }
    }

    /// <summary>
    /// Converts the items into the values the <c>UPDATE</c> binds, dropping the chunks with no
    /// terms and rejecting any vector the HNSW index could not hold. Synchronous on purpose: the
    /// conversion loop belongs outside the async state machine, and validating the whole batch
    /// up front means an oversized vector is refused before anything is written.
    /// </summary>
    private (string DocumentId, int ChunkIndex, PgSparseVector Vector)[] BuildSparseUpdates(
        IReadOnlyList<(EmbeddedChunk Chunk, SparseVector Sparse)> items)
    {
        var updates = new List<(string, int, PgSparseVector)>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var (chunk, sparse) = items[i];
            if (sparse.Count == 0)
                continue; // no terms — nothing to store

            var documentId = (string)chunk.Chunk.DocumentId;
            if (sparse.Count > SparseHnswNonZeroLimit)
                throw new ArgumentException(
                    OversizedSparseVectorMessage(sparse.Count, documentId, chunk.Chunk.ChunkIndex),
                    nameof(items));

            updates.Add((documentId, chunk.Chunk.ChunkIndex, ToPgSparseVector(sparse)));
        }

        return [.. updates];
    }

    /// <summary>
    /// Explains a sparse vector too wide for the HNSW index, naming the option that produced it —
    /// rather than letting pgvector's context-free error surface at insert time.
    /// </summary>
    /// <remarks>
    /// <c>OnnxSpladeOptions.TopTerms</c> defaults to 256, comfortably inside the cap, but nothing
    /// stops a caller raising it.
    /// </remarks>
    private static string OversizedSparseVectorMessage(int nonZeroTerms, string documentId, int chunkIndex) =>
        $"The sparse vector for chunk ('{documentId}', {chunkIndex}) has {nonZeroTerms} non-zero " +
        $"terms, but pgvector's HNSW index rejects more than {SparseHnswNonZeroLimit}. Lower the " +
        "encoder's term budget (OnnxSpladeOptions.TopTerms, which defaults to 256) to " +
        $"{SparseHnswNonZeroLimit} or fewer, or drop the '{SparseIndexName}' index and accept a " +
        "sequential scan — an unindexed sparsevec column holds up to 16000 non-zero terms. " +
        "Nothing was written.";

    /// <summary>
    /// Wraps the contract's sparse vector in pgvector's wire type. <b>The index bases differ:</b>
    /// SPLADE term ids are 0-based vocabulary indices and a <c>sparsevec</c> literal is 1-based
    /// (<c>{i:v,...}/dim</c>). <see cref="PgSparseVector"/> owns that shift — its
    /// <c>Indices</c> stay 0-based on the .NET side and it adds/removes the 1 when formatting and
    /// parsing — so nothing here shifts them a second time. A round-trip test pins it.
    /// </summary>
    private PgSparseVector ToPgSparseVector(SparseVector sparse) =>
        new(_sparseVocabularySize, sparse.Indices, sparse.Values);
}
