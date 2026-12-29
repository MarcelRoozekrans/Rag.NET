using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Rag.NET.Raptor.Store;

/// <summary>SQLite-backed implementation of <see cref="IRaptorLeafStore"/>.</summary>
/// <remarks>
/// The store keeps one connection, which SQLite's .NET provider does not allow two threads to use at
/// once, so every call takes a lock: an ingest and a re-index can reach the store together.
/// </remarks>
public sealed class SqliteRaptorLeafStore : IRaptorLeafStore
{
    private readonly SqliteConnection _connection;
    private readonly Lock _gate = new();

    /// <summary>Opens or creates the backing database.</summary>
    /// <param name="connectionStringOrPath">A file path, or <c>:memory:</c>.</param>
    public SqliteRaptorLeafStore(string connectionStringOrPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionStringOrPath);

        var connectionString = string.Equals(connectionStringOrPath, ":memory:", StringComparison.Ordinal)
            ? "Data Source=:memory:"
            : $"Data Source={connectionStringOrPath}";

        _connection = new SqliteConnection(connectionString);
        _connection.Open();

        // Create the schema here, as SqliteCostLedger and SqliteEmbeddingVersionStore already do.
        // The store is unusable without it, the statement is CREATE TABLE IF NOT EXISTS against a
        // connection this constructor just opened, and doing it here is what lets the RAPTOR
        // builder drop its InitializeAsync().GetAwaiter().GetResult() (#353).
        EnsureSchema();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Optional: the constructor has already done this. Kept because <see cref="IRaptorLeafStore"/>
    /// declares it and it is idempotent, so calling it defensively costs one cheap statement.
    /// </remarks>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            EnsureSchema();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public bool SupportsUpdateEmbeddings => true;

    private void EnsureSchema()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS leaves (
                document_id TEXT NOT NULL,
                chunk_index INTEGER NOT NULL,
                text TEXT NOT NULL,
                embedding BLOB NOT NULL,
                embedding_model TEXT,
                PRIMARY KEY (document_id, chunk_index)
            );
            """;
        cmd.ExecuteNonQuery();

        AddEmbeddingModelIfMissing();
    }

    /// <summary>Adds <c>embedding_model</c> to a table created before it existed (#1104).</summary>
    /// <remarks>
    /// Nullable and without a default: nothing recorded which model embedded an older leaf. Two hosts
    /// that open one file at the same time can both find the column absent. The loser's ALTER fails,
    /// and the filter then finds the column there; any other failure still propagates.
    /// </remarks>
    private void AddEmbeddingModelIfMissing()
    {
        if (HasEmbeddingModel())
        {
            return;
        }

        using var alter = _connection.CreateCommand();
        alter.CommandText = "ALTER TABLE leaves ADD COLUMN embedding_model TEXT;";
        try
        {
            alter.ExecuteNonQuery();
        }
        catch (SqliteException) when (HasEmbeddingModel())
        {
            // Another host added it between the check and this ALTER.
        }
    }

    private bool HasEmbeddingModel()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('leaves') WHERE name = 'embedding_model' COLLATE NOCASE;";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    /// <inheritdoc />
    public Task AddLeavesAsync(IReadOnlyList<RaptorLeaf> leaves, CancellationToken cancellationToken = default)
    {
        WriteEach(
            """
            INSERT INTO leaves (document_id, chunk_index, text, embedding, embedding_model)
            VALUES ($doc, $idx, $text, $emb, $model)
            ON CONFLICT(document_id, chunk_index)
            DO UPDATE SET text = excluded.text, embedding = excluded.embedding, embedding_model = excluded.embedding_model;
            """,
            leaves,
            cancellationToken);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateEmbeddingsAsync(IReadOnlyList<RaptorLeaf> leaves, CancellationToken cancellationToken = default)
    {
        WriteEach(
            """
            UPDATE leaves SET embedding = $emb, embedding_model = $model
            WHERE document_id = $doc AND chunk_index = $idx AND text = $text;
            """,
            leaves,
            cancellationToken);
        return Task.CompletedTask;
    }

    /// <summary>Runs one statement for each leaf, all in one transaction.</summary>
    private void WriteEach(string sql, IReadOnlyList<RaptorLeaf> leaves, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(leaves);
        if (leaves.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            var doc = AddParameter(cmd, "$doc");
            var idx = AddParameter(cmd, "$idx");
            var text = AddParameter(cmd, "$text");
            var emb = AddParameter(cmd, "$emb");
            var model = AddParameter(cmd, "$model");

            foreach (var leaf in leaves)
            {
                cancellationToken.ThrowIfCancellationRequested();
                doc.Value = leaf.DocumentId;
                idx.Value = leaf.ChunkIndex;
                text.Value = leaf.Text;
                emb.Value = ToBlob(leaf.Embedding);
                model.Value = (object?)leaf.EmbeddingModel ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private static SqliteParameter AddParameter(SqliteCommand cmd, string name)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        cmd.Parameters.Add(parameter);
        return parameter;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RaptorLeaf>> GetAllLeavesAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<RaptorLeaf>();
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT document_id, chunk_index, text, embedding, embedding_model FROM leaves;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(new RaptorLeaf(
                    reader.GetString(0),
                    reader.GetInt32(1),
                    reader.GetString(2),
                    FromBlob((byte[])reader[3]))
                {
                    EmbeddingModel = reader.IsDBNull(4) ? null : reader.GetString(4),
                });
            }
        }

        return Task.FromResult<IReadOnlyList<RaptorLeaf>>(results);
    }

    /// <inheritdoc />
    public Task<int> CountAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM leaves;";
            var scalar = cmd.ExecuteScalar();
            return Task.FromResult(Convert.ToInt32(scalar, CultureInfo.InvariantCulture));
        }
    }

    /// <inheritdoc />
    public Task RemoveDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(documentId);
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM leaves WHERE document_id = $doc;";
            AddParameter(cmd, "$doc").Value = documentId;
            cmd.ExecuteNonQuery();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    private static byte[] ToBlob(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] FromBlob(byte[] blob)
    {
        var vector = new float[blob.Length / sizeof(float)];
        Buffer.BlockCopy(blob, 0, vector, 0, blob.Length);
        return vector;
    }
}
