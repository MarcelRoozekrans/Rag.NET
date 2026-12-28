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
}
