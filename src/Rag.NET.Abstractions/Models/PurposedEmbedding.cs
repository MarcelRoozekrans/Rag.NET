using Microsoft.Extensions.AI;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET;

/// <summary>
/// The one place Rag.NET calls a dense embedding generator for a purpose (#888). Every call site
/// goes through it, so the sites cannot drift apart in how they apply the hook.
/// </summary>
internal static class PurposedEmbedding
{
    /// <summary>
    /// Embeds <paramref name="values"/> for <paramref name="purpose"/>. Without
    /// <paramref name="purposes"/> it passes no options, which is the call Rag.NET made before the
    /// hook existed.
    /// </summary>
    internal static Task<GeneratedEmbeddings<Embedding<float>>> EmbedAsync(
        this IEmbeddingGenerator<string, Embedding<float>> embedder,
        IEnumerable<string> values,
        EmbeddingPurpose purpose,
        EmbeddingPurposeOptions? purposes,
        CancellationToken cancellationToken)
    {
        var options = purposes?.Hook(purpose);
        return embedder.GenerateAsync(values, options, cancellationToken);
    }
}
