using Microsoft.Extensions.AI;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Retrieval;

/// <summary>
/// Limits a dense search to chunks of the active embedding model, for
/// <see cref="EmbeddingVersioningOptions.SearchActiveModelOnly"/> (#1104). Shared by the vector-store
/// and ensemble behaviors, and by the two caches, whose entries hold such results.
/// </summary>
internal static class ActiveModelFilter
{
    private const string UnknownModel =
        "Cannot search: EmbeddingVersioningOptions.SearchActiveModelOnly is on, but the embedding model identity is "
        + "unresolvable. The embedding generator exposes no EmbeddingGeneratorMetadata with a model id — set "
        + "EmbeddingVersioningOptions.ModelId explicitly (UseEmbeddingVersioning(o => o.ModelId = \"...\")), or turn "
        + "SearchActiveModelOnly off to search chunks of every model.";

    /// <summary>Whether the option is on.</summary>
    internal static bool IsOn(EmbeddingVersioningOptions? versioning) => versioning?.SearchActiveModelOnly == true;

    /// <summary>
    /// The filter a dense search gets: the request's own, plus the active model when the option is on.
    /// </summary>
    /// <param name="requested">The request's own filter; it is not changed.</param>
    /// <param name="versioning">The versioning options, if any.</param>
    /// <param name="embedder">The embedder that embeds the query.</param>
    /// <param name="embeddingPurpose">The purpose hook, whose profile is part of the identity, if any.</param>
    /// <param name="filter">The filter to search with.</param>
    /// <returns>
    /// <see langword="false"/> when the request asks for another model, so no chunk can match.
    /// </returns>
    /// <exception cref="ActiveModelFilterException">The option is on and no identity resolves.</exception>
    internal static bool TryApply(
        IDictionary<string, MetadataValue>? requested,
        EmbeddingVersioningOptions? versioning,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        out IDictionary<string, MetadataValue>? filter)
    {
        filter = requested;
        if (!IsOn(versioning))
            return true;

        MetadataValue active = EmbeddingModelIdentity.Resolve(embedder, versioning, embeddingPurpose)
            ?? throw new ActiveModelFilterException(UnknownModel);

        var combined = requested is null
            ? new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
            : new Dictionary<string, MetadataValue>(requested, StringComparer.Ordinal);
        if (!combined.TryAdd(ReservedMetadataKeys.EmbeddingModel, active)
            && combined[ReservedMetadataKeys.EmbeddingModel] != active)
        {
            return false;
        }

        filter = combined;
        return true;
    }
}
