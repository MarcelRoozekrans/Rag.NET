using Microsoft.Extensions.AI;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

[Singleton(As = typeof(VectorStoreBehavior))]
public sealed class VectorStoreBehavior : IRetrievalBehavior
{
    [Inject] public IVectorStore VectorStore { get; set; } = null!;
    [Inject] public IEmbeddingGenerator<string, Embedding<float>> Embedder { get; set; } = null!;
    /// <summary>Turns the purpose of each embedding call into options; none when not registered (#888).</summary>
    [Inject(Required = false)] public EmbeddingPurposeOptions? EmbeddingPurposeOptions { get; set; }
    /// <summary>Says whether dense search is limited to chunks of the active model (#1104).</summary>
    [Inject(Required = false)] public EmbeddingVersioningOptions? VersioningOptions { get; set; }

    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        var opts = ctx.Options;
        if (!ActiveModelFilter.TryApply(opts.MetadataFilter, VersioningOptions, Embedder, EmbeddingPurposeOptions, out var filter))
            return [];

        var searchOptions = new SearchOptions
        {
            TopK = opts.TopK,
            MinScore = opts.MinScore,
            MetadataFilter = filter,
        };

        var queryVector = await QueryVectorResolver.ResolveAsync(opts, ctx.Query, Embedder, EmbeddingPurposeOptions, ct).ConfigureAwait(false);

        var results = await VectorStore.SearchAsync(queryVector, searchOptions, ct).ConfigureAwait(false);
        // Terminal — does not call next
        return results;
    }
}
