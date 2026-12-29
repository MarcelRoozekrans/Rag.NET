using Rag.NET.Models.Options;

namespace Rag.NET.Retrieval;

/// <summary>
/// <see cref="EmbeddingVersioningOptions.SearchActiveModelOnly"/> is on and the active model has no
/// identity to filter on. A type of its own, so that a step which skips a failed search does not
/// report a wrong configuration as "nothing found" (#1104).
/// </summary>
internal sealed class ActiveModelUnknownException() : InvalidOperationException(
    "Cannot search: EmbeddingVersioningOptions.SearchActiveModelOnly is on, but the embedding model identity is "
    + "unresolvable. The embedding generator exposes no EmbeddingGeneratorMetadata with a model id — set "
    + "EmbeddingVersioningOptions.ModelId explicitly (UseEmbeddingVersioning(o => o.ModelId = \"...\")), or turn "
    + "SearchActiveModelOnly off to search chunks of every model.");
