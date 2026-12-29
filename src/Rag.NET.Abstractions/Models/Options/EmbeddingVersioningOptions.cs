namespace Rag.NET.Models.Options;

/// <summary>Options for embedding version stamping and stale re-indexing.</summary>
public sealed class EmbeddingVersioningOptions
{
    /// <summary>
    /// Explicit embedding model identity override. Takes precedence over the identity
    /// derived from the generator's <c>EmbeddingGeneratorMetadata</c>. Set this for
    /// adapters that expose no metadata — without either source, versioning is disabled
    /// (never guessed).
    /// </summary>
    public string? ModelId { get; set; }

    /// <summary>Path to the SQLite database file. Created if it does not exist.</summary>
    public string DatabasePath { get; set; } = "rag-embedding-versions.db";

    /// <summary>
    /// Whether <c>ReindexStaleAsync</c> also re-indexes documents that have no version stamp,
    /// because they were ingested before versioning was on. Off by default: a first run on a large
    /// corpus would re-embed all of it. Either way the run lists them in
    /// <c>ReindexResult.Unstamped</c> when it is not re-indexing them. Needs an
    /// <c>IRagDataManager</c>, the only place that knows which documents exist.
    /// </summary>
    /// <remarks>
    /// It also re-indexes a document whose own stamp is current when its first chunk, its first
    /// RAPTOR summary or its first graph chunk in a shared store has no
    /// <see cref="ReservedMetadataKeys.EmbeddingModel"/> (#1104). That costs one lookup per document,
    /// and needs a store that can read back every chunk by key; on any other the run logs a warning.
    /// </remarks>
    public bool IncludeUnstamped { get; set; }

    /// <summary>
    /// Whether the dense search of <c>RetrieveAsync</c> and <c>AskAsync</c> returns only chunks
    /// that the active embedding model embedded, by their
    /// <see cref="ReservedMetadataKeys.EmbeddingModel"/> (#1104). Off by default in 3.x; Rag.NET 4.0
    /// turns it on. After a switch of model, chunks of the old one and chunks without a model are
    /// then absent from dense results until <c>ReindexStaleAsync</c> has re-embedded them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Keyword and learned sparse search still find chunks of every model, except in a store's own
    /// hybrid query, which takes one filter for both halves. Combined with a request's own filter on
    /// the same key, a request that asks for another model gets no dense results.
    /// </para>
    /// <para>
    /// When the active model's identity cannot be resolved, a dense search fails instead of running
    /// without the filter; set <see cref="ModelId"/>. The store must be able to filter on the key. On
    /// Redis that means declaring it in <c>filterableMetadataKeys</c> before the index is created.
    /// </para>
    /// </remarks>
    public bool SearchActiveModelOnly { get; set; }
}
