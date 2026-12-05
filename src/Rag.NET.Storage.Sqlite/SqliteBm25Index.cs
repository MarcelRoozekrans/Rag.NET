using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Search;

namespace Rag.NET.Storage;

/// <summary>
/// Write-through SQLite-backed BM25 index. Wraps <see cref="InMemoryBm25Index"/>.
/// Lazy-initialises on first use: creates tables, applies stale guard, loads persisted data.
/// </summary>
/// <remarks>
/// It keeps its own copy of each chunk's metadata, which keyword and ensemble hits carry. It
/// implements <see cref="IChunkMetadataWritable"/> and <see cref="IChunkMetadataCountable"/> so that
/// copy can be tagged and counted like the vector store's (#1166); <c>ChunkMetadataTagger</c>
/// writes both.
/// </remarks>
public sealed class SqliteBm25Index : IBm25Index, IChunkMetadataWritable, IChunkMetadataCountable, IChunkMetadataSyncable
{
    private readonly InMemoryBm25Index _memory;
    private readonly string _dbPath;
    private readonly string? _collectionName;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    // Serializes SetChunkMetadataAsync from its read to its publish to the search copy, so the
    // search copy is updated in commit order. Without it a write that committed first can publish
    // its older snapshot over a later one, and a repeat cannot repair that: the persisted rows
    // already hold the value.
    private readonly SemaphoreSlim _metadataWriteLock = new(1, 1);
    private volatile bool _initialised;
    private bool _disposed;

    public SqliteBm25Index(string dbPath, string? collectionName = null, SynonymMap? synonymMap = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        _dbPath = dbPath;
        _collectionName = collectionName;
        _memory = new InMemoryBm25Index(synonymMap);
    }

    /// <inheritdoc/>
    public int Add(TextChunk chunk)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialised();

        // The in-memory index allocates, and it has been seeded above every id LoadIntoMemory
        // restored -- so an id handed out here cannot collide with one already persisted. Before
        // #490 the caller allocated from a counter that restarted at 0 each process, and this
        // line dropped the chunk while the INSERT below overwrote the previous document's row.
        var docId = _memory.Add(chunk);
        using var conn = SqliteStoreHelper.OpenConnection(_dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO bm25_docs
                (doc_id, document_id, chunk_index, start_position, end_position, chunk_text, metadata_json)
            VALUES
                ($docId, $documentId, $chunkIndex, $startPos, $endPos, $text, $meta)
            """;
        cmd.Parameters.AddWithValue("$docId", docId);
        cmd.Parameters.AddWithValue("$documentId", (string)chunk.DocumentId);
        cmd.Parameters.AddWithValue("$chunkIndex", chunk.ChunkIndex);
        cmd.Parameters.AddWithValue("$startPos", chunk.StartPosition);
        cmd.Parameters.AddWithValue("$endPos", chunk.EndPosition);
        cmd.Parameters.AddWithValue("$text", chunk.Text);
        cmd.Parameters.AddWithValue("$meta", MetadataSerializer.SerializeMetadata(chunk.Metadata));
        cmd.ExecuteNonQuery();
        return docId;
    }

    public void Remove(string documentId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialised();
        _memory.Remove(documentId);
        using var conn = SqliteStoreHelper.OpenConnection(_dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM bm25_docs WHERE document_id = $docId";
        cmd.Parameters.AddWithValue("$docId", documentId);
        cmd.ExecuteNonQuery();
    }

    /// <inheritdoc />
    /// <remarks>
    /// The filter is forwarded rather than pushed into SQL: this type is a write-through wrapper
    /// over <see cref="InMemoryBm25Index"/> and every search already runs in memory. The
    /// <c>metadata_json</c> column rehydrates chunks on load; it is not queried here.
    /// </remarks>
    public IReadOnlyList<(TextChunk chunk, double score)> Search(
        string query, int topK, IDictionary<string, MetadataValue>? metadataFilter = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialised();
        return _memory.Search(query, topK, metadataFilter);
    }

    /// <summary>
    /// Explicitly initialises the SQLite backing store. Call this during application startup
    /// (e.g. from a hosted service or DI setup) to avoid blocking thread-pool threads
    /// on the first <see cref="Add"/> or <see cref="Search"/> call.
    /// </summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialised) return Task.CompletedTask;
        return Task.Run(() =>
        {
            _initLock.Wait(cancellationToken);
            try
            {
                if (_initialised) return;
                InitialiseCore();
                _initialised = true;
            }
            finally
            {
                _initLock.Release();
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Counts the persisted rows, which the in-memory copy mirrors.</remarks>
    public Task<long> CountChunksMissingKeyAsync(
        string key, IDictionary<string, MetadataValue>? filter, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInitialised();

        using var conn = SqliteStoreHelper.OpenConnection(_dbPath);
        long count = 0;
        foreach (var (_, chunk) in ReadRows(conn, transaction: null))
        {
            if (!chunk.Metadata.ContainsKey(key) && MetadataFilterMatcher.Matches(chunk, filter))
                count++;
        }

        return Task.FromResult(count);
    }

    /// <inheritdoc />
    /// <remarks>The same read as <see cref="SetChunkMetadataAsync"/>, without the write.</remarks>
    public Task<long> CountChunksToSetAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInitialised();

        using var conn = SqliteStoreHelper.OpenConnection(_dbPath);
        long count = 0;
        foreach (var (_, chunk) in ReadRows(conn, transaction: null))
        {
            if (InMemoryBm25Index.WouldChange(chunk, key, value, filter, overwrite))
                count++;
        }

        return Task.FromResult(count);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One transaction reads the rows, picks those that change, and rewrites their serialized
    /// metadata, so the persisted write is all or nothing. The in-memory copy that searches read is
    /// updated after the commit, from the rows the transaction changed. Writes on one instance run
    /// one at a time, so the search copy always ends at the latest committed state.
    /// </remarks>
    public async Task<long> SetChunkMetadataAsync(
        string key,
        MetadataValue value,
        IDictionary<string, MetadataValue>? filter,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInitialised();

        await _metadataWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await WriteMetadataAsync(
                key,
                chunk => InMemoryBm25Index.WouldChange(chunk, key, value, filter, overwrite) ? value : (MetadataValue?)null)
                .ConfigureAwait(false);
        }
        finally
        {
            _metadataWriteLock.Release();
        }
    }

    /// <inheritdoc />
    /// <remarks>Reads the persisted rows, which the in-memory copy mirrors.</remarks>
    public Task<IReadOnlyList<(ChunkKey Key, MetadataValue? Value)>> GetChunkMetadataValuesAsync(
        string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInitialised();

        using var conn = SqliteStoreHelper.OpenConnection(_dbPath);
        var values = new List<(ChunkKey Key, MetadataValue? Value)>();
        foreach (var (_, chunk) in ReadRows(conn, transaction: null))
        {
            values.Add((
                new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex),
                chunk.Metadata.TryGetValue(key, out var value) ? value : (MetadataValue?)null));
        }

        return Task.FromResult<IReadOnlyList<(ChunkKey Key, MetadataValue? Value)>>(values);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One transaction, then the in-memory copy, in the same order and under the same lock as
    /// <see cref="SetChunkMetadataAsync"/>.
    /// </remarks>
    public async Task<long> SetChunkMetadataValuesAsync(
        string key, IReadOnlyDictionary<ChunkKey, MetadataValue> values, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(values);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureInitialised();

        await _metadataWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await WriteMetadataAsync(
                key,
                chunk => values.TryGetValue(new ChunkKey(chunk.DocumentId.Value, chunk.ChunkIndex), out var value)
                    && !(chunk.Metadata.TryGetValue(key, out var existing) && existing == value)
                        ? value
                        : (MetadataValue?)null)
                .ConfigureAwait(false);
        }
        finally
        {
            _metadataWriteLock.Release();
        }
    }

    // Sets key on each row for which newValue returns a value, in one transaction, then publishes
    // the changed rows to the in-memory copy. The caller holds _metadataWriteLock.
    private async Task<long> WriteMetadataAsync(string key, Func<TextChunk, MetadataValue?> newValue)
    {
        var changes = new List<(int DocId, IDictionary<string, MetadataValue> Metadata)>();
        using (var conn = SqliteStoreHelper.OpenConnection(_dbPath))
        using (var transaction = conn.BeginTransaction())
        {
            foreach (var (docId, chunk) in ReadRows(conn, transaction))
            {
                if (newValue(chunk) is { } value)
                    changes.Add((docId, InMemoryBm25Index.WithEntry(chunk.Metadata, key, value)));
            }

            using var update = conn.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE bm25_docs SET metadata_json = $meta WHERE doc_id = $docId";
            var meta = update.Parameters.Add("$meta", SqliteType.Text);
            var id = update.Parameters.Add("$docId", SqliteType.Integer);
            foreach (var (docId, metadata) in changes)
            {
                meta.Value = MetadataSerializer.SerializeMetadata(metadata);
                id.Value = docId;
                update.ExecuteNonQuery();
            }

            transaction.Commit();
        }

        if (AfterMetadataCommitForTest is { } hook)
            await hook().ConfigureAwait(false);

        _memory.ReplaceMetadata(changes);
        return changes.Count;
    }

    /// <summary>Test hook: runs after the metadata write commits and before the search copy is updated.</summary>
    internal Func<Task>? AfterMetadataCommitForTest { get; set; }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureInitialised();
        await _memory.ClearAsync(cancellationToken).ConfigureAwait(false);
        using var conn = SqliteStoreHelper.OpenConnection(_dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM bm25_docs";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _memory.Dispose();
        _initLock.Dispose();
        _metadataWriteLock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void EnsureInitialised()
    {
        if (_initialised) return;
        _initLock.Wait();
        try
        {
            if (_initialised) return;
            InitialiseCore();
            _initialised = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private void InitialiseCore()
    {
        using var conn = SqliteStoreHelper.OpenConnection(_dbPath);
        CreateSchema(conn);

        if (_collectionName is not null)
        {
            var storedName = conn.ReadRagMetadata("bm25_collection_name");
            if (storedName is not null && !string.Equals(storedName, _collectionName, StringComparison.Ordinal))
            {
                ClearData(conn);
            }
            conn.WriteRagMetadata("bm25_collection_name", _collectionName);
        }

        LoadIntoMemory(conn);
    }

    private static void CreateSchema(SqliteConnection conn)
    {
        conn.EnsureRagMetadataTable();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS bm25_docs (
                doc_id         INTEGER NOT NULL PRIMARY KEY,
                document_id    TEXT NOT NULL,
                chunk_index    INTEGER NOT NULL,
                start_position INTEGER NOT NULL DEFAULT 0,
                end_position   INTEGER NOT NULL DEFAULT 0,
                chunk_text     TEXT NOT NULL,
                metadata_json  TEXT NOT NULL DEFAULT '{}'
            );

            -- Remove() deletes by document_id, and StorageBehavior calls it before every ingest
            -- (including first-time ingests, which match nothing). Without this index that is a
            -- full table scan per ingested document.
            CREATE INDEX IF NOT EXISTS ix_bm25_docs_document_id ON bm25_docs(document_id);
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ClearData(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM bm25_docs; DELETE FROM rag_metadata WHERE key = 'bm25_collection_name';";
        cmd.ExecuteNonQuery();
    }

    private void LoadIntoMemory(SqliteConnection conn)
    {
        foreach (ref readonly var row in CollectionsMarshal.AsSpan(ReadRows(conn, transaction: null)))
            _memory.AddWithId(row.docId, row.chunk);
    }

    private static List<(int docId, TextChunk chunk)> ReadRows(SqliteConnection conn, SqliteTransaction? transaction)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT doc_id, document_id, chunk_index, start_position, end_position, chunk_text, metadata_json FROM bm25_docs";
        using var reader = cmd.ExecuteReader();
        var rows = new List<(int docId, TextChunk chunk)>();
        while (reader.Read())
        {
            var docId = reader.GetInt32(0);
            var documentId = reader.GetString(1);
            var chunkIndex = reader.GetInt32(2);
            var metadata = MetadataSerializer.DeserializeMetadataOrThrow(
                reader.GetString(6),
                $"SQLite BM25 index row (document '{documentId}', chunk {chunkIndex}), metadata_json column");

            var chunk = new TextChunk
            {
                DocumentId = new DocumentId(documentId),
                ChunkIndex = chunkIndex,
                StartPosition = reader.GetInt32(3),
                EndPosition = reader.GetInt32(4),
                Text = reader.GetString(5),
                Metadata = metadata,
            };
            rows.Add((docId, chunk));
        }

        return rows;
    }
}
