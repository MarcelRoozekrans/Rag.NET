using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace Rag.NET.Graph;

/// <summary>SQLite-backed implementation of <see cref="IGraphStore"/>.</summary>
public sealed class SqliteGraphStore : IGraphStore
{
    private readonly SqliteConnection _connection;

    /// <summary>
    /// Serialises every operation on <see cref="_connection"/> (#1113). The store is a singleton, so
    /// concurrent ingests and queries reach one <see cref="SqliteConnection"/>, which is not
    /// thread-safe: overlapping <c>BeginTransaction</c> calls throw, and a command can run inside
    /// another operation's transaction. A connection per operation would give an in-memory database
    /// one empty database per call, so the access is serialised instead. Every public member takes
    /// the lock for its whole body; the operations are synchronous, so it is never held across an
    /// await.
    /// </summary>
    private readonly Lock _gate = new();

    public SqliteGraphStore(string connectionStringOrPath)
    {
        var connectionString = string.Equals(connectionStringOrPath, ":memory:", StringComparison.Ordinal)
            ? "Data Source=:memory:"
            : $"Data Source={connectionStringOrPath}";

        _connection = new SqliteConnection(connectionString);
        _connection.Open();
        var contributionsExisted = TableExists("entity_contributions");
        _contributionsReady = contributionsExisted;
        CreateTables();
        CreateVersionTables();
        Migrate();
        UpgradeProvenance(contributionsExisted);
    }

    /// <summary>
    /// Whether <c>entity_contributions</c> exists and holds every entity, so writes keep it current.
    /// </summary>
    /// <remarks>
    /// False only while a file written before #1112 is opened: <see cref="FoldExistingKeys"/> then
    /// rewrites entities before the table exists, and <see cref="UpgradeProvenance"/> seeds it from
    /// the result.
    /// </remarks>
    private bool _contributionsReady;

    /// <summary>Creates what removing one document reads (#1112), seeding it on a file from before.</summary>
    /// <remarks>
    /// One transaction, so a process stopped part way leaves a file without the table, and the next
    /// open seeds it again. Committing the table first and seeding it after would leave legacy
    /// entities with no contribution on the next open, where removal would never find them.
    /// </remarks>
    /// <param name="contributionsExisted">Whether the table existed before this store opened the file.</param>
    private void UpgradeProvenance(bool contributionsExisted)
    {
        using var transaction = _connection.BeginTransaction();
        CreateProvenanceTables();
        if (!contributionsExisted)
        {
            SeedContributions();
        }

        transaction.Commit();
        _contributionsReady = true;
    }

    /// <summary>Creates what removing one document from the graph reads (#1112).</summary>
    private void CreateProvenanceTables()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
                -- #1112. One row per entity and document: the text and source chunks that document
                -- contributed to the entity. The entities row holds their union, so removing a document
                -- removes its part of a merged entity and keeps every other document's part. A
                -- document_id of '' holds text written with no source document.
                CREATE TABLE IF NOT EXISTS entity_contributions (
                    entity_name TEXT NOT NULL,
                    document_id TEXT NOT NULL,
                    description TEXT NOT NULL,
                    source_chunk_ids TEXT,
                    type TEXT,
                    PRIMARY KEY (entity_name, document_id)
                );

                CREATE INDEX IF NOT EXISTS ix_entity_contributions_document ON entity_contributions(document_id);
                CREATE INDEX IF NOT EXISTS ix_relationships_document ON relationships(source_document_id);
                """;
        cmd.ExecuteNonQuery();

        // Each contribution's type, so removing a document restores the type the others gave.
        EnsureColumn("entity_contributions", "type");
    }

    /// <summary>Reports whether the database already holds a table.</summary>
    /// <param name="table">Table name.</param>
    /// <returns><see langword="true"/> when the table exists.</returns>
    private bool TableExists(string table)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $table";
        cmd.Parameters.Add(new SqliteParameter("$table", table));
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private void CreateTables()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS entities (
                name TEXT PRIMARY KEY,
                display_name TEXT,
                type TEXT NOT NULL,
                description TEXT NOT NULL,
                page_rank REAL DEFAULT 0,
                source_document_id TEXT,
                source_chunk_ids TEXT
            );

            CREATE TABLE IF NOT EXISTS relationships (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_entity TEXT NOT NULL,
                target_entity TEXT NOT NULL,
                source_display TEXT,
                target_display TEXT,
                description TEXT NOT NULL,
                weight REAL DEFAULT 1.0,
                source_document_id TEXT,
                source_chunk_ids TEXT
            );

            CREATE TABLE IF NOT EXISTS communities (
                id INTEGER NOT NULL,
                level INTEGER NOT NULL,
                report_summary TEXT,
                generation INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS community_members (
                community_id INTEGER NOT NULL,
                entity_name TEXT NOT NULL
            );

            -- #297. Without these, every neighbour lookup is a full scan of `relationships` --
            -- ~45,000 scans of 147,021 rows over one MultiHop-RAG query pass.
            --
            -- Plain (BINARY) indexes, which only became usable once the queries stopped saying
            -- COLLATE NOCASE. While they did, an index like this was IGNORED: EXPLAIN QUERY PLAN
            -- reported SCAN with it present, because an index's collation must match the
            -- predicate's. Adding COLLATE NOCASE to the index instead would have worked and would
            -- have cemented ASCII-only folding into the schema, which is #299's correctness bug.
            CREATE INDEX IF NOT EXISTS ix_relationships_source ON relationships(source_entity);
            CREATE INDEX IF NOT EXISTS ix_relationships_target ON relationships(target_entity);
            CREATE INDEX IF NOT EXISTS ix_community_members_entity ON community_members(entity_name);
            CREATE INDEX IF NOT EXISTS ix_community_members_community ON community_members(community_id);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Creates the graph version and the report publication record (#1129).</summary>
    /// <remarks>
    /// <c>graph_version</c> moves with every graph write, <c>last_generation</c> numbers community
    /// commits, <c>current_generation</c> is the communities' generation and <c>retry_mark</c> is the
    /// graph version a refused detection run saw; one row per key.
    /// </remarks>
    private void CreateVersionTables()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS graph_state (
                key TEXT PRIMARY KEY,
                value INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS report_publications (
                generation INTEGER PRIMARY KEY,
                built_from INTEGER NOT NULL,
                state TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Reduces an entity name to the key the store compares and joins on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Case folding happens here, in .NET, and no longer in SQL (#299).</b> The schema used
    /// <c>COLLATE NOCASE</c>, which folds <c>A</c>-<c>Z</c> and nothing else, while the callers key
    /// their dictionaries and visited-sets on <see cref="StringComparer.OrdinalIgnoreCase"/>, which
    /// folds Unicode. The two disagreed on every non-ASCII name: <c>Ångström</c> and <c>ångström</c>
    /// were one entity in memory and two rows in the graph, so merging half-worked on any corpus
    /// that was not English.
    /// </para>
    /// <para>
    /// <b><see cref="string.ToUpperInvariant"/> rather than <c>ToLowerInvariant</c>.</b> Upper-casing
    /// is the documented choice for canonical comparison keys — lower-casing loses distinctions in
    /// some scripts and does not round-trip — and it is the direction
    /// <see cref="StringComparer.OrdinalIgnoreCase"/> itself uses, which is the comparer this has to
    /// agree with. Invariant, so the Turkish dotless-i does not make the key culture-dependent.
    /// </para>
    /// <para>
    /// The original casing is not lost: it is kept in <c>display_name</c> and returned to callers, so
    /// reports and prompts still read <c>Angela Merkel</c> rather than a folded key.
    /// </para>
    /// </remarks>
    /// <param name="name">The entity name as the caller wrote it.</param>
    /// <returns>The comparison key.</returns>
    private static string Fold(string name) => name.ToUpperInvariant();

    /// <summary>
    /// Brings a database written before #299 up to the current schema and key convention.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two things changed and both are invisible to <c>CREATE TABLE IF NOT EXISTS</c>, which does
    /// nothing to a table that already exists: the display columns are new, and entity keys are now
    /// folded by <see cref="Fold"/> rather than compared with <c>COLLATE NOCASE</c>. An untouched old
    /// file would fail on the first query mentioning <c>display_name</c>, and — worse — its unfolded
    /// keys would silently never match a folded lookup.
    /// </para>
    /// <para>
    /// <b>Folding can collide, and the collision is the bug being fixed.</b> A file written before
    /// this may hold <c>Ångström</c> and <c>ångström</c> as two rows, because <c>NOCASE</c> did not
    /// fold them. Folding makes them one key, so the rows are merged the same way
    /// <see cref="AddEntitiesAsync"/>'s <c>ON CONFLICT</c> merges them — descriptions joined, first
    /// spelling kept for display — rather than one silently overwriting the other.
    /// </para>
    /// <para>
    /// Cheap on the common path: an in-memory store and any file already written by this version
    /// need no row rewriting, and the check is one pass over the names.
    /// </para>
    /// </remarks>
    private void Migrate()
    {
        EnsureColumn("entities", "display_name");
        EnsureColumn("relationships", "source_display");
        EnsureColumn("relationships", "target_display");
        EnsureColumn("relationships", "source_chunk_ids");
        EnsureColumn("communities", "generation", "INTEGER NOT NULL DEFAULT 0");
        FoldExistingKeys();
    }

    /// <summary>Gives every entity written before #1112 one contribution.</summary>
    /// <remarks>
    /// <para>
    /// A row written before #1112 does not record which document wrote which part of its
    /// description, so the whole row becomes one contribution under its
    /// <c>source_document_id</c>, the last document that wrote it. Removing that document removes
    /// the row's old text; text other documents add afterwards is kept. Re-ingesting into an empty
    /// graph store gives exact per-document provenance.
    /// </para>
    /// <para>
    /// Runs inside <see cref="UpgradeProvenance"/>'s transaction, after <see cref="FoldExistingKeys"/>
    /// has merged the keys, so each folded entity gets one contribution.
    /// </para>
    /// </remarks>
    private void SeedContributions()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO entity_contributions (entity_name, document_id, description, source_chunk_ids, type)
            SELECT name, COALESCE(source_document_id, ''), description, source_chunk_ids, type FROM entities;
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Adds a column when the table does not already have it.</summary>
    /// <param name="table">Table to inspect.</param>
    /// <param name="column">Column that must exist.</param>
    /// <param name="definition">The column's type and constraints; a nullable TEXT by default.</param>
    private void EnsureColumn(string table, string column, string definition = "TEXT")
    {
        using var check = _connection.CreateCommand();
        // Table and column names are literals from this file, never caller input.
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
        {
            return;
        }

        using var alter = _connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        alter.ExecuteNonQuery();
    }

    /// <summary>Rewrites any keys that predate <see cref="Fold"/>, merging rows that now collide.</summary>
    private void FoldExistingKeys()
    {
        var entities = ReadEntitiesForMigration(out var needsFolding);
        if (!needsFolding)
        {
            return;
        }

        using var transaction = _connection.BeginTransaction();

        using (var clear = _connection.CreateCommand())
        {
            clear.CommandText = "DELETE FROM entities";
            clear.ExecuteNonQuery();
        }

        // Re-inserted through the normal upsert, so colliding rows merge by the same rule new writes
        // use rather than by a second, migration-only definition of "merge".
        foreach (ref readonly var entity in CollectionsMarshal.AsSpan(entities))
        {
            UpsertEntity(entity);
        }

        using (var rels = _connection.CreateCommand())
        {
            rels.CommandText = """
                UPDATE relationships
                SET source_display = COALESCE(source_display, source_entity),
                    target_display = COALESCE(target_display, target_entity)
                """;
            rels.ExecuteNonQuery();
        }

        FoldColumn("relationships", "source_entity");
        FoldColumn("relationships", "target_entity");
        FoldColumn("community_members", "entity_name");

        transaction.Commit();
    }

    /// <summary>Reads every entity, reporting whether any key predates <see cref="Fold"/>.</summary>
    /// <param name="needsFolding">Set when at least one stored key is not already folded.</param>
    /// <returns>The entities, carrying their display spelling as their name.</returns>
    private List<GraphEntity> ReadEntitiesForMigration(out bool needsFolding)
    {
        var entities = new List<GraphEntity>();
        needsFolding = false;

        using var read = _connection.CreateCommand();
        read.CommandText =
            "SELECT name, COALESCE(display_name, name), type, description, page_rank, source_document_id, source_chunk_ids FROM entities";
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            var stored = reader.GetString(0);
            if (!string.Equals(stored, Fold(stored), StringComparison.Ordinal))
            {
                needsFolding = true;
            }

            entities.Add(new GraphEntity(reader.GetString(1), reader.GetString(2), reader.GetString(3))
            {
                PageRankScore = reader.GetDouble(4),
                SourceDocumentId = reader.IsDBNull(5) ? null : reader.GetString(5),
                SourceChunkIds = reader.IsDBNull(6) || string.IsNullOrEmpty(reader.GetString(6))
                    ? []
                    : ParseChunkIds(reader.GetString(6)),
            });
        }

        return entities;
    }

    /// <summary>Rewrites one text column through <see cref="Fold"/>, row by row.</summary>
    /// <remarks>
    /// In .NET rather than SQL because SQLite's <c>upper()</c> folds ASCII only — the very limitation
    /// this migration exists to escape, and an easy way to write a migration that does nothing.
    /// </remarks>
    /// <param name="table">Table to rewrite.</param>
    /// <param name="column">Column holding entity names.</param>
    private void FoldColumn(string table, string column)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        using (var read = _connection.CreateCommand())
        {
            read.CommandText = $"SELECT DISTINCT {column} FROM {table}";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                _ = values.Add(reader.GetString(0));
            }
        }

        foreach (var value in values)
        {
            var folded = Fold(value);
            if (string.Equals(value, folded, StringComparison.Ordinal))
            {
                continue;
            }

            using var update = _connection.CreateCommand();
            update.CommandText = $"UPDATE {table} SET {column} = $folded WHERE {column} = $original";
            update.Parameters.Add(new SqliteParameter("$folded", folded));
            update.Parameters.Add(new SqliteParameter("$original", value));
            update.ExecuteNonQuery();
        }
    }

    public Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(entities);

            using var transaction = _connection.BeginTransaction();

            foreach (var entity in entities)
            {
                ct.ThrowIfCancellationRequested();
                UpsertEntity(entity);
            }

            BumpGraphVersion();
            transaction.Commit();
            return Task.CompletedTask;
        }
    }

    /// <summary>Inserts or merges one entity, inside whatever transaction the caller holds.</summary>
    /// <remarks>
    /// Extracted so the migration in <see cref="FoldExistingKeys"/> re-inserts through exactly this
    /// rule rather than a second, migration-only definition of "merge" that could drift from it.
    /// Opens no transaction of its own for the same reason: both callers already have one.
    /// </remarks>
    /// <param name="entity">The entity to write.</param>
    private void UpsertEntity(GraphEntity entity)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO entities (name, display_name, type, description, page_rank, source_document_id, source_chunk_ids)
            VALUES ($name, $displayName, $type, $description, $pageRank, $sourceDocumentId, $sourceChunkIds)
            ON CONFLICT(name) DO UPDATE SET
                display_name = COALESCE(entities.display_name, $displayName),
                type = $type,
                description = entities.description || char(10) || $description,
                page_rank = $pageRank,
                source_document_id = COALESCE($sourceDocumentId, entities.source_document_id),
                source_chunk_ids = $mergedChunkIds
            """;

        // The key is folded; the caller's spelling is kept for display. First spelling wins on merge
        // (COALESCE above), so an entity does not change how it reads because a later document
        // happened to shout its name.
        cmd.Parameters.Add(new SqliteParameter("$name", Fold(entity.Name)));
        cmd.Parameters.Add(new SqliteParameter("$displayName", entity.Name));
        cmd.Parameters.Add(new SqliteParameter("$type", entity.Type));
        cmd.Parameters.Add(new SqliteParameter("$description", entity.Description));
        cmd.Parameters.Add(new SqliteParameter("$pageRank", SqliteType.Real) { Value = entity.PageRankScore });
        cmd.Parameters.Add(new SqliteParameter("$sourceDocumentId", entity.SourceDocumentId ?? (object)DBNull.Value));
        cmd.Parameters.Add(new SqliteParameter("$sourceChunkIds", entity.SourceChunkIds.Count > 0
            ? FormatChunkIds(entity.SourceChunkIds)
            : (object)DBNull.Value));

        var merged = MergeProvenance(ReadChunkIds(Fold(entity.Name)), entity.SourceChunkIds);
        cmd.Parameters.Add(new SqliteParameter("$mergedChunkIds", merged.Count > 0
            ? FormatChunkIds(merged)
            : (object)DBNull.Value));
        cmd.ExecuteNonQuery();

        UpsertContribution(entity);
    }

    /// <summary>Records the text and chunks one document added to an entity.</summary>
    /// <remarks>
    /// Merged by the same rule as the entities row, so the row is always the union of its
    /// contributions, and <see cref="RebuildEntity"/> can derive it again once one is removed.
    /// </remarks>
    /// <param name="entity">The entity being written.</param>
    private void UpsertContribution(GraphEntity entity)
    {
        if (!_contributionsReady)
        {
            return;
        }

        var name = Fold(entity.Name);
        var document = entity.SourceDocumentId ?? string.Empty;

        List<string>? stored;
        using (var read = _connection.CreateCommand())
        {
            read.CommandText =
                "SELECT COALESCE(source_chunk_ids, '') FROM entity_contributions WHERE entity_name = $name AND document_id = $document";
            read.Parameters.Add(new SqliteParameter("$name", name));
            read.Parameters.Add(new SqliteParameter("$document", document));
            stored = read.ExecuteScalar() is string ids ? [.. ParseStoredChunkIds(ids)] : null;
        }

        var merged = MergeProvenance(stored, entity.SourceChunkIds);

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO entity_contributions (entity_name, document_id, description, source_chunk_ids, type)
            VALUES ($name, $document, $description, $chunkIds, $type)
            ON CONFLICT(entity_name, document_id) DO UPDATE SET
                description = entity_contributions.description || char(10) || $description,
                source_chunk_ids = $chunkIds,
                type = $type
            """;
        cmd.Parameters.Add(new SqliteParameter("$name", name));
        cmd.Parameters.Add(new SqliteParameter("$document", document));
        cmd.Parameters.Add(new SqliteParameter("$description", entity.Description));
        cmd.Parameters.Add(new SqliteParameter("$type", entity.Type));
        cmd.Parameters.Add(new SqliteParameter("$chunkIds", merged.Count > 0
            ? FormatChunkIds(merged)
            : (object)DBNull.Value));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Merges the source chunk ids of text being appended to text already stored.</summary>
    /// <remarks>
    /// The union of both, plus <see cref="UnsourcedChunkId"/> when one side has text but no source
    /// chunks: the merged text then holds a part no listed chunk accounts for.
    /// </remarks>
    /// <param name="stored">Ids already stored; <see langword="null"/> when nothing is stored yet.</param>
    /// <param name="added">Ids of the text being added.</param>
    /// <returns>The ids to store.</returns>
    private static List<string> MergeProvenance(List<string>? stored, IReadOnlyList<string> added)
    {
        var unsourcedMerge = stored is not null && (stored.Count == 0 || added.Count == 0);
        var merged = MergeChunkIds(stored ?? [], added);
        if (unsourcedMerge && !merged.Contains(UnsourcedChunkId, StringComparer.Ordinal))
        {
            merged.Add(UnsourcedChunkId);
        }

        return merged;
    }

    /// <summary>Reads stored source chunk ids, where an empty value means none.</summary>
    /// <param name="stored">The stored value.</param>
    /// <returns>The ids.</returns>
    private static string[] ParseStoredChunkIds(string stored) =>
        string.IsNullOrEmpty(stored) ? [] : ParseChunkIds(stored);

    /// <summary>
    /// Marks a merged entity whose description holds text that no source chunk accounts for.
    /// </summary>
    /// <remarks>
    /// Added when an entity with no source chunks is merged into an existing row, or a sourced one
    /// into a row that has none: the description then holds text the listed chunks did not write.
    /// It is not a chunk id and never resolves to one, so a reader that checks provenance, such as
    /// GraphRAG's retrieval guards (#1111), cannot check the row and leaves it out, rather than
    /// judging the unsourced text by the sources of the rest.
    /// </remarks>
    public const string UnsourcedChunkId = "unsourced";

    /// <summary>Reads the source chunk ids an entity row already holds.</summary>
    /// <param name="foldedName">The entity's key.</param>
    /// <returns>The stored ids; empty when the row has none; <see langword="null"/> when there is no row.</returns>
    private List<string>? ReadChunkIds(string foldedName)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT source_chunk_ids FROM entities WHERE name = $name";
        cmd.Parameters.Add(new SqliteParameter("$name", foldedName));
        return cmd.ExecuteScalar() switch
        {
            null => null,
            string stored => [.. ParseChunkIds(stored)],
            _ => [],
        };
    }

    /// <summary>Writes source chunk ids as a JSON array of strings.</summary>
    /// <remarks>
    /// A JSON array rather than a comma-joined list, which the store wrote until #1111. A document id
    /// may contain a comma, so <c>public_0,secret_0</c> read back as two ids naming other documents,
    /// and GraphRAG's retrieval guards checked those instead of the real source.
    /// </remarks>
    /// <param name="ids">The ids.</param>
    /// <returns>The stored form.</returns>
    private static string FormatChunkIds(IReadOnlyList<string> ids)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var id in ids)
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Reads source chunk ids in either stored form.</summary>
    /// <remarks>
    /// A JSON array is read as written. Anything else is a row written before #1111, a comma-joined
    /// list, and is split as it always was: for those rows a comma inside a document id cannot be
    /// recovered, which re-ingesting the corpus fixes.
    /// </remarks>
    /// <param name="stored">The stored value.</param>
    /// <returns>The ids.</returns>
    private static string[] ParseChunkIds(string stored)
    {
        return stored.StartsWith('[') && TryParseJsonIds(stored) is { } ids
            ? ids
            : stored.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Reads a JSON array of strings, or nothing when the value is not one.</summary>
    /// <remarks>
    /// An old comma-joined row can start with <c>[</c> too, when its first document id does, so a
    /// value that is not a JSON array of strings falls back to the comma split rather than throwing.
    /// Throwing here would stop the store opening, because the migration reads every row.
    /// </remarks>
    /// <param name="stored">The stored value.</param>
    /// <returns>The ids, or <see langword="null"/> when the value is not a JSON array of strings.</returns>
    private static string[]? TryParseJsonIds(string stored)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(stored);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return null;
            }

            var ids = new string[document.RootElement.GetArrayLength()];
            var i = 0;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != System.Text.Json.JsonValueKind.String)
                {
                    return null;
                }

                ids[i++] = element.GetString()!;
            }

            return ids;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Unions stored and new source chunk ids, keeping first-seen order and dropping repeats.</summary>
    /// <remarks>
    /// A merge appends the new description to the stored one, so the row's provenance has to cover
    /// every chunk whose text it now holds. It replaced the stored ids until #1111, which let a
    /// description written partly from a restricted chunk be judged by a permitted chunk alone.
    /// </remarks>
    /// <param name="stored">Ids already on the row.</param>
    /// <param name="added">Ids from the extraction being merged in.</param>
    /// <returns>The union.</returns>
    private static List<string> MergeChunkIds(List<string> stored, IReadOnlyList<string> added)
    {
        var seen = new HashSet<string>(stored, StringComparer.Ordinal);
        foreach (var id in added)
        {
            if (seen.Add(id))
            {
                stored.Add(id);
            }
        }

        return stored;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// An <c>UPDATE</c> of the one column, not an upsert: a name with no row is a name the caller
    /// computed a score for and the store never had, and inventing an entity with an empty
    /// description to hold a number would be worse than ignoring it.
    /// </remarks>
    public Task SetPageRankScoresAsync(
        IReadOnlyDictionary<string, double> scores, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(scores);

            using var transaction = _connection.BeginTransaction();

            foreach (var (name, score) in scores)
            {
                ct.ThrowIfCancellationRequested();

                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "UPDATE entities SET page_rank = $pageRank WHERE name = $name";
                cmd.Parameters.Add(new SqliteParameter("$pageRank", SqliteType.Real) { Value = score });
                cmd.Parameters.Add(new SqliteParameter("$name", Fold(name)));
                cmd.ExecuteNonQuery();
            }

            transaction.Commit();
            return Task.CompletedTask;
        }
    }

    public Task AddRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();

            foreach (var rel in relationships)
            {
                ct.ThrowIfCancellationRequested();

                using var cmd = _connection.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO relationships (source_entity, target_entity, source_display, target_display, description, weight, source_document_id, source_chunk_ids)
                    VALUES ($source, $target, $sourceDisplay, $targetDisplay, $description, $weight, $sourceDocumentId, $sourceChunkIds)
                    """;
                // Folded, because these are joined against entities.name and walked by
                // GetNeighborsAsync. An unfolded endpoint is an edge to an entity that cannot be found.
                //
                // The caller's spelling is kept alongside, per endpoint, because reads must not hand
                // back the folded key — an existing test caught exactly that, expecting "Microsoft" and
                // receiving "MICROSOFT".
                //
                // Resolving the spelling by joining to entities.display_name was tried first and does
                // not work: an endpoint need not be an entity. In that same test "GraphRAG" appears only
                // as a relationship target and has no entities row, so the join found nothing and fell
                // back to the folded key. The relationship has to carry its own.
                cmd.Parameters.Add(new SqliteParameter("$source", Fold(rel.SourceEntity)));
                cmd.Parameters.Add(new SqliteParameter("$target", Fold(rel.TargetEntity)));
                cmd.Parameters.Add(new SqliteParameter("$sourceDisplay", rel.SourceEntity));
                cmd.Parameters.Add(new SqliteParameter("$targetDisplay", rel.TargetEntity));
                cmd.Parameters.Add(new SqliteParameter("$description", rel.Description));
                cmd.Parameters.Add(new SqliteParameter("$weight", SqliteType.Real) { Value = rel.Weight });
                cmd.Parameters.Add(new SqliteParameter("$sourceDocumentId", rel.SourceDocumentId ?? (object)DBNull.Value));
                cmd.Parameters.Add(new SqliteParameter("$sourceChunkIds", rel.SourceChunkIds.Count > 0
                    ? FormatChunkIds(rel.SourceChunkIds)
                    : (object)DBNull.Value));
                cmd.ExecuteNonQuery();
            }

            BumpGraphVersion();
            transaction.Commit();
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(string entityName, int depth, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entityName };
            var frontier = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entityName };
            var result = new List<GraphEntity>();

            for (int i = 0; i < depth; i++)
            {
                ct.ThrowIfCancellationRequested();
                var nextFrontier = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var node in frontier)
                {
                    using var cmd = _connection.CreateCommand();
                    cmd.CommandText = """
                        SELECT CASE WHEN source_entity = $name THEN target_entity ELSE source_entity END AS neighbor
                        FROM relationships
                        WHERE source_entity = $name OR target_entity = $name
                        """;
                    cmd.Parameters.Add(new SqliteParameter("$name", Fold(node)));

                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var neighbor = reader.GetString(0);
                        if (visited.Add(neighbor))
                        {
                            nextFrontier.Add(neighbor);
                        }
                    }
                }

                foreach (var neighbor in nextFrontier)
                {
                    var entity = LoadEntity(neighbor);
                    if (entity is not null)
                    {
                        result.Add(entity);
                    }
                }

                frontier = nextFrontier;
            }

            return Task.FromResult<IReadOnlyList<GraphEntity>>(result);
        }
    }

    public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(string entityName, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var result = new List<GraphRelationship>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(source_display, source_entity),
                       COALESCE(target_display, target_entity),
                       description, weight, source_document_id, source_chunk_ids
                FROM relationships
                WHERE source_entity = $name OR target_entity = $name
                """;
            cmd.Parameters.Add(new SqliteParameter("$name", Fold(entityName)));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result.Add(ReadRelationship(reader));
            }

            return Task.FromResult<IReadOnlyList<GraphRelationship>>(result);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Writes outside the publication record of <see cref="CommitCommunitiesAsync"/>, so the
    /// communities are unversioned: generation 0, whatever generation they carry, and a report
    /// set is due for them (#1129). The generation counter is kept, so later commits still get
    /// generations no earlier commit used.
    /// </remarks>
    public Task SetCommunitiesAsync(IReadOnlyList<Community> communities, CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            WriteCommunities(communities, generation: 0, ct);
            WriteState("current_generation", 0);
            transaction.Commit();
            return Task.CompletedTask;
        }
    }

    /// <summary>Replaces the communities, inside the caller's transaction.</summary>
    /// <param name="communities">The communities.</param>
    /// <param name="generation">The generation to write them under; 0 for unversioned communities.</param>
    /// <param name="ct">Cancels the write.</param>
    private void WriteCommunities(IReadOnlyList<Community> communities, long generation, CancellationToken ct)
    {
        using (var deleteMembers = _connection.CreateCommand())
        {
            deleteMembers.CommandText = "DELETE FROM community_members";
            deleteMembers.ExecuteNonQuery();
        }

        using (var deleteCommunities = _connection.CreateCommand())
        {
            deleteCommunities.CommandText = "DELETE FROM communities";
            deleteCommunities.ExecuteNonQuery();
        }

        foreach (var community in communities)
        {
            ct.ThrowIfCancellationRequested();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO communities (id, level, report_summary, generation)
                VALUES ($id, $level, $reportSummary, $generation)
                """;
            cmd.Parameters.Add(new SqliteParameter("$generation", SqliteType.Integer) { Value = generation });
            cmd.Parameters.Add(new SqliteParameter("$id", SqliteType.Integer) { Value = community.Id });
            cmd.Parameters.Add(new SqliteParameter("$level", SqliteType.Integer) { Value = community.Level });
            cmd.Parameters.Add(new SqliteParameter("$reportSummary", community.ReportSummary ?? (object)DBNull.Value));
            cmd.ExecuteNonQuery();

            foreach (var member in community.MemberEntities)
            {
                using var memberCmd = _connection.CreateCommand();
                memberCmd.CommandText = """
                    INSERT INTO community_members (community_id, entity_name)
                    VALUES ($communityId, $entityName)
                    """;
                memberCmd.Parameters.Add(new SqliteParameter("$communityId", SqliteType.Integer) { Value = community.Id });
                memberCmd.Parameters.Add(new SqliteParameter("$entityName", Fold(member)));
                memberCmd.ExecuteNonQuery();
            }
        }
    }

    public Task<IReadOnlyList<Community>> GetCommunitiesForEntityAsync(string entityName, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var result = new List<Community>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT c.id, c.level, c.report_summary, c.generation
                FROM communities c
                INNER JOIN community_members cm ON cm.community_id = c.id
                WHERE cm.entity_name = $name
                """;
            cmd.Parameters.Add(new SqliteParameter("$name", Fold(entityName)));

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var communityId = reader.GetInt32(0);
                var level = reader.GetInt32(1);
                var reportSummary = reader.IsDBNull(2) ? null : reader.GetString(2);
                var members = LoadCommunityMembers(communityId);
                result.Add(new Community(communityId, level, members, reportSummary) { Generation = reader.GetInt64(3) });
            }

            return Task.FromResult<IReadOnlyList<Community>>(result);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The rows and the graph version are read in one transaction, so a write through another
    /// connection lands in both or in neither (#1129).
    /// </remarks>
    public Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction(deferred: true);
            var entities = new List<GraphEntity>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(display_name, name), type, description, page_rank, source_document_id, source_chunk_ids FROM entities";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    entities.Add(ReadEntity(reader));
                }
            }

            var relationships = new List<GraphRelationship>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT COALESCE(source_display, source_entity),
                           COALESCE(target_display, target_entity),
                           description, weight, source_document_id, source_chunk_ids
                    FROM relationships
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    relationships.Add(ReadRelationship(reader));
                }
            }

            var communityMap = new Dictionary<int, (int Level, string? ReportSummary, long Generation)>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = "SELECT id, level, report_summary, generation FROM communities";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    communityMap[reader.GetInt32(0)] = (
                        reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3));
                }
            }

            var communities = new List<Community>();
            foreach (var (id, (level, reportSummary, generation)) in communityMap)
            {
                var members = LoadCommunityMembers(id);
                communities.Add(new Community(id, level, members, reportSummary) { Generation = generation });
            }

            var version = ReadState("graph_version") ?? 0;
            transaction.Commit();
            return Task.FromResult(new GraphSnapshot(entities, relationships, communities) { Version = version });
        }
    }

    /// <remarks>
    /// The same removal as <see cref="RemoveDocumentAsync"/>. It deleted every entity whose last
    /// writer was the document until #1112, which took other documents' text with it and left the
    /// document's text in every entity another document wrote last.
    /// </remarks>
    public Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default) =>
        RemoveDocumentAsync(documentId, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// Reads <c>entity_contributions</c>, so a document whose entities were merged into rows another
    /// document wrote last still lists them. A contribution stored before its type was kept, on a
    /// file from before that column, reports the entity row's type only when the row names its
    /// document as its source, since the row's type is that writer's; any other reports none.
    /// </remarks>
    public Task<IReadOnlyList<GraphContribution>> GetDocumentContributionsAsync(
        string documentId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentException.ThrowIfNullOrEmpty(documentId);
            ct.ThrowIfCancellationRequested();

            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(e.display_name, c.entity_name),
                    CASE WHEN c.type IS NOT NULL THEN c.type
                        WHEN e.source_document_id = c.document_id THEN e.type END
                FROM entity_contributions c
                LEFT JOIN entities e ON e.name = c.entity_name
                WHERE c.document_id = $document
                """;
            cmd.Parameters.Add(new SqliteParameter("$document", documentId));

            var found = new List<GraphContribution>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                found.Add(new GraphContribution(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
            }

            return Task.FromResult<IReadOnlyList<GraphContribution>>(found);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Removes the document's contributions and relationships in one transaction. Each entity it
    /// contributed to is derived again from the contributions left, and goes, with its community
    /// memberships, when none are left.
    /// </remarks>
    public Task<IReadOnlyList<int>> RemoveDocumentAsync(string documentId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentException.ThrowIfNullOrEmpty(documentId);

            using var transaction = _connection.BeginTransaction();

            var dropped = DropTouchedReports(documentId);

            var entities = new List<string>();
            using (var read = _connection.CreateCommand())
            {
                read.CommandText = "SELECT entity_name FROM entity_contributions WHERE document_id = $document";
                read.Parameters.Add(new SqliteParameter("$document", documentId));
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    entities.Add(reader.GetString(0));
                }
            }

            using (var delete = _connection.CreateCommand())
            {
                delete.CommandText = """
                    DELETE FROM entity_contributions WHERE document_id = $document;
                    DELETE FROM relationships WHERE source_document_id = $document;
                    """;
                delete.Parameters.Add(new SqliteParameter("$document", documentId));
                delete.ExecuteNonQuery();
            }

            foreach (var entity in entities)
            {
                ct.ThrowIfCancellationRequested();
                RebuildEntity(entity);
            }

            BumpGraphVersion();
            transaction.Commit();
            return Task.FromResult<IReadOnlyList<int>>(dropped);
        }
    }

    /// <summary>Clears the report of every community holding an entity or edge the document wrote.</summary>
    /// <param name="documentId">The document being removed.</param>
    /// <returns>The ids of the communities whose report was cleared.</returns>
    private List<int> DropTouchedReports(string documentId)
    {
        var dropped = new List<int>();
        using (var read = _connection.CreateCommand())
        {
            read.CommandText = """
                SELECT DISTINCT c.id
                FROM communities c
                INNER JOIN community_members cm ON cm.community_id = c.id
                WHERE c.report_summary IS NOT NULL AND cm.entity_name IN (
                    SELECT entity_name FROM entity_contributions WHERE document_id = $document
                    UNION SELECT source_entity FROM relationships WHERE source_document_id = $document
                    UNION SELECT target_entity FROM relationships WHERE source_document_id = $document)
                """;
            read.Parameters.Add(new SqliteParameter("$document", documentId));
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                dropped.Add(reader.GetInt32(0));
            }
        }

        foreach (var id in dropped)
        {
            using var clear = _connection.CreateCommand();
            clear.CommandText = "UPDATE communities SET report_summary = NULL WHERE id = $id";
            clear.Parameters.Add(new SqliteParameter("$id", SqliteType.Integer) { Value = id });
            clear.ExecuteNonQuery();
        }

        return dropped;
    }

    /// <summary>Deletes an entity no contribution is left for, with its community memberships.</summary>
    /// <param name="name">The entity's key.</param>
    private void DeleteEntity(string name)
    {
        using var delete = _connection.CreateCommand();
        delete.CommandText = """
            DELETE FROM entities WHERE name = $name;
            DELETE FROM community_members WHERE entity_name = $name;
            """;
        delete.Parameters.Add(new SqliteParameter("$name", name));
        delete.ExecuteNonQuery();
    }

    /// <summary>Derives an entity row again from the contributions it has left.</summary>
    /// <remarks>
    /// Contributions are read in the order they were first written, and their source chunk ids are
    /// merged by the rule <see cref="UpsertEntity"/> uses, so the row reads as if the removed
    /// document had never been ingested.
    /// </remarks>
    /// <param name="name">The entity's key.</param>
    private void RebuildEntity(string name)
    {
        var descriptions = new List<string>();
        List<string>? chunkIds = null;
        string? lastDocument = null;
        string? lastType = null;

        using (var read = _connection.CreateCommand())
        {
            read.CommandText = """
                SELECT document_id, description, COALESCE(source_chunk_ids, ''), type
                FROM entity_contributions
                WHERE entity_name = $name
                ORDER BY rowid
                """;
            read.Parameters.Add(new SqliteParameter("$name", name));
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var document = reader.GetString(0);
                if (document.Length > 0)
                {
                    lastDocument = document;
                }

                descriptions.Add(reader.GetString(1));
                if (!reader.IsDBNull(3))
                {
                    lastType = reader.GetString(3);
                }

                chunkIds = MergeProvenance(chunkIds, ParseStoredChunkIds(reader.GetString(2)));
            }
        }

        if (chunkIds is null)
        {
            DeleteEntity(name);
            return;
        }

        using var write = _connection.CreateCommand();
        write.Parameters.Add(new SqliteParameter("$name", name));

        write.CommandText = """
            UPDATE entities
            SET description = $description,
                source_chunk_ids = $chunkIds,
                source_document_id = $document,
                type = COALESCE($type, type)
            WHERE name = $name
            """;
        write.Parameters.Add(new SqliteParameter("$description", string.Join('\n', descriptions)));
        write.Parameters.Add(new SqliteParameter("$chunkIds", chunkIds.Count > 0
            ? FormatChunkIds(chunkIds)
            : (object)DBNull.Value));
        write.Parameters.Add(new SqliteParameter("$document", lastDocument ?? (object)DBNull.Value));
        write.Parameters.Add(new SqliteParameter("$type", lastType ?? (object)DBNull.Value));
        write.ExecuteNonQuery();
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _connection.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One query with an <c>IN</c> list over the folded names, rather than the interface default's
    /// whole-graph read. The names are folded here because that is what the primary key holds; the
    /// rows come back with their display spelling, as every other read does.
    /// </remarks>
    public Task<IReadOnlyList<GraphEntity>> GetEntitiesAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(names);

            var found = new List<GraphEntity>(names.Count);
            if (names.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<GraphEntity>>(found);
            }

            using var cmd = _connection.CreateCommand();
            cmd.CommandText =
                "SELECT COALESCE(display_name, name), type, description, page_rank, source_document_id, source_chunk_ids " +
                "FROM entities WHERE name IN (" + BindNames(cmd, names) + ")";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                found.Add(ReadEntity(reader));
            }

            return Task.FromResult<IReadOnlyList<GraphEntity>>(found);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// Two grouped counts summed, rather than one query per name. An entity's degree is the number
    /// of relationships naming it at <i>either</i> end, and the two indexes added in #297 cover the
    /// two halves separately — a single predicate over both columns cannot use both indexes.
    /// </para>
    /// <para>
    /// Names absent from the relationships table are reported as 0 rather than omitted, so a caller
    /// ranking by degree does not have to distinguish "no edges" from "not asked about".
    /// </para>
    /// </remarks>
    public Task<IReadOnlyDictionary<string, int>> GetDegreesAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(names);

            var degrees = new Dictionary<string, int>(names.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < names.Count; i++)
            {
                degrees[names[i]] = 0;
            }

            if (names.Count > 0)
            {
                AddDegrees(degrees, "source_entity", names, ct);
                AddDegrees(degrees, "target_entity", names, ct);
            }

            return Task.FromResult<IReadOnlyDictionary<string, int>>(degrees);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One query, so an edge between two selected entities is returned once — the default's
    /// per-name loop finds it twice and relies on de-duplication to notice.
    /// </remarks>
    public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(names);

            var result = new List<GraphRelationship>();
            if (names.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<GraphRelationship>>(result);
            }

            using var cmd = _connection.CreateCommand();
            var bound = BindNames(cmd, names);
            cmd.CommandText =
                "SELECT COALESCE(source_display, source_entity), " +
                "COALESCE(target_display, target_entity), " +
                "description, weight, source_document_id, source_chunk_ids " +
                "FROM relationships " +
                "WHERE source_entity IN (" + bound + ") OR target_entity IN (" + bound + ")";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                result.Add(ReadRelationship(reader));
            }

            return Task.FromResult<IReadOnlyList<GraphRelationship>>(result);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One query for the communities, then one member read each — rather than the default's query
    /// per name followed by a member read per community per name.
    /// </remarks>
    public Task<IReadOnlyList<Community>> GetCommunitiesForEntitiesAsync(
        IReadOnlyList<string> names, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(names);

            var result = new List<Community>();
            if (names.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<Community>>(result);
            }

            var found = new List<(int Id, int Level, string? Report, long Generation)>();
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText =
                    "SELECT DISTINCT c.id, c.level, c.report_summary, c.generation FROM communities c " +
                    "INNER JOIN community_members cm ON cm.community_id = c.id " +
                    "WHERE cm.entity_name IN (" + BindNames(cmd, names) + ")";

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    found.Add((reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3)));
                }
            }

            for (var i = 0; i < found.Count; i++)
            {
                result.Add(new Community(
                    found[i].Id, found[i].Level, LoadCommunityMembers(found[i].Id), found[i].Report)
                {
                    Generation = found[i].Generation,
                });
            }

            return Task.FromResult<IReadOnlyList<Community>>(result);
        }
    }

    /// <inheritdoc/>
    /// <remarks>One query for the communities, then one member read each.</remarks>
    public Task<IReadOnlyList<Community>> GetCommunitiesAsync(
        IReadOnlyCollection<int> ids, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(ids);

            var result = new List<Community>();
            if (ids.Count == 0)
            {
                return Task.FromResult<IReadOnlyList<Community>>(result);
            }

            var found = new List<(int Id, int Level, string? Report, long Generation)>();
            using (var cmd = _connection.CreateCommand())
            {
                var placeholders = new List<string>(ids.Count);
                foreach (var id in ids)
                {
                    var name = "$c" + placeholders.Count.ToString(CultureInfo.InvariantCulture);
                    placeholders.Add(name);
                    cmd.Parameters.Add(new SqliteParameter(name, SqliteType.Integer) { Value = id });
                }

                cmd.CommandText =
                    "SELECT id, level, report_summary, generation FROM communities WHERE id IN (" +
                    string.Join(",", placeholders) + ")";

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    found.Add((reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3)));
                }
            }

            for (var i = 0; i < found.Count; i++)
            {
                result.Add(new Community(
                    found[i].Id, found[i].Level, LoadCommunityMembers(found[i].Id), found[i].Report)
                {
                    Generation = found[i].Generation,
                });
            }

            return Task.FromResult<IReadOnlyList<Community>>(result);
        }
    }

    /// <summary>Adds degrees counted over one endpoint column into the running totals.</summary>
    /// <param name="degrees">Totals by entity name, pre-seeded with every requested name.</param>
    /// <param name="column">The endpoint column to group by.</param>
    /// <param name="names">Entity names, in any casing.</param>
    /// <param name="ct">Cancels the read.</param>
    private void AddDegrees(
        Dictionary<string, int> degrees, string column, IReadOnlyList<string> names, CancellationToken ct)
    {
        using var cmd = _connection.CreateCommand();

        // `column` is one of two literals from this file, never caller input.
        cmd.CommandText =
            "SELECT " + column + ", COUNT(*) FROM relationships WHERE " + column + " IN (" +
            BindNames(cmd, names) + ") GROUP BY " + column;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();

            // Keyed on the folded name the row holds; the dictionary compares case-insensitively,
            // so a caller asking about "Ångström" finds the count stored under the folded key.
            var name = reader.GetString(0);
            degrees[name] = (degrees.TryGetValue(name, out var running) ? running : 0) + reader.GetInt32(1);
        }
    }

    /// <summary>Binds folded entity names as numbered parameters and returns the IN list.</summary>
    /// <remarks>
    /// Parameterised rather than interpolated: entity names come from a language model by way of
    /// extraction, so they are the least trustworthy strings in the system. Names are folded to
    /// match the primary key, and duplicates are left in — SQLite ignores them and de-duplicating
    /// here would cost more than it saves.
    /// </remarks>
    /// <param name="cmd">Command to bind on.</param>
    /// <param name="names">Entity names, in any casing.</param>
    /// <returns>A comma-separated parameter list for an <c>IN</c> clause.</returns>
    private static string BindNames(SqliteCommand cmd, IReadOnlyList<string> names)
    {
        var placeholders = new string[names.Count];
        for (var i = 0; i < names.Count; i++)
        {
            var parameter = "$n" + i.ToString(CultureInfo.InvariantCulture);
            placeholders[i] = parameter;
            cmd.Parameters.Add(new SqliteParameter(parameter, Fold(names[i])));
        }

        return string.Join(",", placeholders);
    }

    private GraphEntity? LoadEntity(string name)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(display_name, name), type, description, page_rank, source_document_id, source_chunk_ids FROM entities WHERE name = $name";
        cmd.Parameters.Add(new SqliteParameter("$name", Fold(name)));

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadEntity(reader) : null;
    }

    private static GraphEntity ReadEntity(SqliteDataReader reader)
    {
        var sourceChunkIds = reader.IsDBNull(5) || string.IsNullOrEmpty(reader.GetString(5))
            ? []
            : ParseChunkIds(reader.GetString(5));

        return new GraphEntity(reader.GetString(0), reader.GetString(1), reader.GetString(2))
        {
            PageRankScore = reader.GetDouble(3),
            SourceDocumentId = reader.IsDBNull(4) ? null : reader.GetString(4),
            SourceChunkIds = sourceChunkIds,
        };
    }

    /// <summary>Materialises one relationship from the shared six-column projection.</summary>
    /// <remarks>
    /// Shared so the two call sites cannot drift in what they select or what they read back — the
    /// kind of drift that adds a column to one query and leaves the other silently returning
    /// relationships with no provenance, which local search would read as relationships that came
    /// from nowhere.
    /// </remarks>
    /// <param name="reader">Positioned on a row of
    /// <c>source_display, target_display, description, weight, source_document_id, source_chunk_ids</c>.</param>
    /// <returns>The relationship.</returns>
    private static GraphRelationship ReadRelationship(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDouble(3))
        {
            SourceDocumentId = reader.IsDBNull(4) ? null : reader.GetString(4),
            SourceChunkIds = reader.IsDBNull(5) || string.IsNullOrEmpty(reader.GetString(5))
                ? []
                : ParseChunkIds(reader.GetString(5)),
        };

    private List<string> LoadCommunityMembers(int communityId)
    {
        var members = new List<string>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT entity_name FROM community_members WHERE community_id = $id";
        cmd.Parameters.Add(new SqliteParameter("$id", SqliteType.Integer) { Value = communityId });

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            members.Add(reader.GetString(0));
        }

        return members;
    }

    /// <inheritdoc/>
    public Task<long?> GetGraphVersionAsync(CancellationToken ct = default) =>
        Task.FromResult<long?>(ReadLocked("graph_version") ?? 0);

    /// <inheritdoc/>
    /// <remarks>
    /// One immediate transaction, which SQLite serialises against every other writer on the file,
    /// through this connection or any other.
    /// </remarks>
    public Task<CommunityCommit> CommitCommunitiesAsync(
        IReadOnlyList<Community> communities, long builtFromVersion, long checkedAtVersion, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(communities);

            using var transaction = _connection.BeginTransaction(deferred: false);
            var current = ReadState("current_generation") ?? 0;
            if (current > 0 && BuiltFrom(current) is { } builtFrom && builtFrom > builtFromVersion)
            {
                return Task.FromResult(new CommunityCommit(CommunityCommitOutcome.Superseded, 0));
            }

            if ((ReadState("graph_version") ?? 0) != checkedAtVersion)
            {
                return Task.FromResult(new CommunityCommit(CommunityCommitOutcome.GraphChanged, 0));
            }

            var generation = (ReadState("last_generation") ?? 0) + 1;
            WriteState("last_generation", generation);
            WriteState("current_generation", generation);
            WriteCommunities(communities, generation, ct);
            using (var record = _connection.CreateCommand())
            {
                record.CommandText = """
                    INSERT INTO report_publications (generation, built_from, state)
                    VALUES ($generation, $builtFrom, 'committed')
                    """;
                record.Parameters.Add(new SqliteParameter("$generation", SqliteType.Integer) { Value = generation });
                record.Parameters.Add(new SqliteParameter("$builtFrom", SqliteType.Integer) { Value = builtFromVersion });
                record.ExecuteNonQuery();
            }

            transaction.Commit();
            return Task.FromResult(new CommunityCommit(CommunityCommitOutcome.Committed, generation));
        }
    }

    /// <inheritdoc/>
    public Task<ReportPublicationState?> GetReportPublicationAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction(deferred: true);
            var current = ReadState("current_generation") ?? 0;
            var mark = ReadState("retry_mark");
            bool due;
            if (current == 0)
            {
                // Communities written before versioning, or by SetCommunitiesAsync, have no record of
                // a published report set, so the next ingest publishes one.
                using var count = _connection.CreateCommand();
                count.CommandText = "SELECT EXISTS (SELECT 1 FROM communities)";
                due = Convert.ToInt64(count.ExecuteScalar(), CultureInfo.InvariantCulture) != 0 || mark is not null;
            }
            else
            {
                var (builtFrom, state) = Publication(current);
                due = !string.Equals(state, "published", StringComparison.Ordinal) || (mark is not null && mark > builtFrom);
            }

            var unretired = new List<long>();
            using (var read = _connection.CreateCommand())
            {
                read.CommandText = "SELECT generation FROM report_publications WHERE state <> 'retired' ORDER BY generation";
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    unretired.Add(reader.GetInt64(0));
                }
            }

            transaction.Commit();
            return Task.FromResult<ReportPublicationState?>(new ReportPublicationState(current, due, unretired));
        }
    }

    /// <inheritdoc/>
    public Task<bool> MarkReportsPublishedAsync(long generation, CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction(deferred: false);
            if ((ReadState("current_generation") ?? 0) != generation)
            {
                return Task.FromResult(false);
            }

            var (builtFrom, _) = Publication(generation);
            SetPublicationState([generation], "published");
            if (ReadState("retry_mark") is { } mark && builtFrom >= mark)
            {
                using var clear = _connection.CreateCommand();
                clear.CommandText = "DELETE FROM graph_state WHERE key = 'retry_mark'";
                clear.ExecuteNonQuery();
            }

            transaction.Commit();
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc/>
    public Task MarkReportsRetiredAsync(IReadOnlyList<long> generations, CancellationToken ct = default)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(generations);

            using var transaction = _connection.BeginTransaction(deferred: false);
            SetPublicationState(generations, "retired");
            transaction.Commit();
            return Task.CompletedTask;
        }
    }

    /// <inheritdoc/>
    public Task MarkReportsDueAsync(long version, CancellationToken ct = default)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction(deferred: false);
            if (ReadState("retry_mark") is not { } mark || version > mark)
            {
                WriteState("retry_mark", version);
            }

            transaction.Commit();
            return Task.CompletedTask;
        }
    }

    /// <summary>Moves the graph version on, inside the caller's write transaction.</summary>
    private void BumpGraphVersion()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO graph_state (key, value) VALUES ('graph_version', 1)
            ON CONFLICT(key) DO UPDATE SET value = value + 1
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Reads one value of <c>graph_state</c>.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The value, or <see langword="null"/> when it was never written.</returns>
    private long? ReadLocked(string key)
    {
        lock (_gate)
        {
            return ReadState(key);
        }
    }

    private long? ReadState(string key)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM graph_state WHERE key = $key";
        cmd.Parameters.Add(new SqliteParameter("$key", key));
        return cmd.ExecuteScalar() is long value ? value : null;
    }

    /// <summary>Writes one value of <c>graph_state</c>.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    private void WriteState(string key, long value)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO graph_state (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        cmd.Parameters.Add(new SqliteParameter("$key", key));
        cmd.Parameters.Add(new SqliteParameter("$value", SqliteType.Integer) { Value = value });
        cmd.ExecuteNonQuery();
    }

    /// <summary>The graph version a generation was built from.</summary>
    /// <param name="generation">The generation.</param>
    /// <returns>The version, or <see langword="null"/> when no record exists.</returns>
    private long? BuiltFrom(long generation) =>
        Publication(generation) is { State: not null } record ? record.BuiltFrom : null;

    /// <summary>Reads a generation's publication record.</summary>
    /// <param name="generation">The generation.</param>
    /// <returns>Its built-from version and state; a null state when there is no record.</returns>
    private (long BuiltFrom, string? State) Publication(long generation)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT built_from, state FROM report_publications WHERE generation = $generation";
        cmd.Parameters.Add(new SqliteParameter("$generation", SqliteType.Integer) { Value = generation });
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetString(1)) : (0, null);
    }

    /// <summary>Sets the state of publication records, inside the caller's transaction.</summary>
    /// <param name="generations">The generations.</param>
    /// <param name="state">The new state.</param>
    private void SetPublicationState(IReadOnlyList<long> generations, string state)
    {
        foreach (var generation in generations)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE report_publications SET state = $state WHERE generation = $generation";
            cmd.Parameters.Add(new SqliteParameter("$state", state));
            cmd.Parameters.Add(new SqliteParameter("$generation", SqliteType.Integer) { Value = generation });
            cmd.ExecuteNonQuery();
        }
    }
}
