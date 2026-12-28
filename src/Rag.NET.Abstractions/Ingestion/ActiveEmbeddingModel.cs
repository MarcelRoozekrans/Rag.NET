using Microsoft.Extensions.AI;
using Rag.NET.Abstractions;
using Rag.NET.Models.Options;

namespace Rag.NET.Ingestion;

/// <summary>
/// The model identity that a writer of the vector store stamps on its chunks, for the writers
/// outside the ingestion pipeline's storage step (#1104).
/// </summary>
/// <param name="versionStore">Embedding versioning is on when this is registered.</param>
/// <param name="embedder">The embedder the identity is read from.</param>
/// <param name="options">The versioning options, if any.</param>
/// <param name="embeddingPurpose">The purpose hook, whose profile joins the identity, if any.</param>
internal sealed class ActiveEmbeddingModel(
    IEmbeddingVersionStore? versionStore,
    IEmbeddingGenerator<string, Embedding<float>>? embedder,
    EmbeddingVersioningOptions? options,
    EmbeddingPurposeOptions? embeddingPurpose)
{
    /// <summary>
    /// The identity, as <see cref="EmbeddingModelIdentity"/> resolves it now, or
    /// <see langword="null"/> when versioning is off or the identity cannot be resolved.
    /// </summary>
    internal string? Id =>
        versionStore is null ? null : EmbeddingModelIdentity.Resolve(embedder, options, embeddingPurpose);

    /// <summary>Reads what is registered in a container.</summary>
    /// <param name="services">The container.</param>
    /// <returns>The model of that container.</returns>
    internal static ActiveEmbeddingModel From(IServiceProvider services) => new(
        (IEmbeddingVersionStore?)services.GetService(typeof(IEmbeddingVersionStore)),
        (IEmbeddingGenerator<string, Embedding<float>>?)services.GetService(typeof(IEmbeddingGenerator<string, Embedding<float>>)),
        (EmbeddingVersioningOptions?)services.GetService(typeof(EmbeddingVersioningOptions)),
        (EmbeddingPurposeOptions?)services.GetService(typeof(EmbeddingPurposeOptions)));
}
