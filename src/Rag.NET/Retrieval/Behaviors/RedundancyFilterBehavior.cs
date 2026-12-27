using Microsoft.Extensions.AI;
using Rag.NET.Abstractions;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.PostRetrieval;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

[Singleton(As = typeof(RedundancyFilterBehavior))]
public sealed class RedundancyFilterBehavior : IRetrievalBehavior
{
    [Inject] public IEmbeddingGenerator<string, Embedding<float>> Embedder { get; set; } = null!;
    /// <summary>Turns the purpose of each embedding call into options; none when not registered (#888).</summary>
    [Inject(Required = false)] public EmbeddingPurposeOptions? EmbeddingPurposeOptions { get; set; }
    /// <summary>Asked for the vectors it already holds, when it implements <see cref="IChunkEmbeddingLookup"/>.</summary>
    [Inject(Required = false)] public IVectorStore? VectorStore { get; set; }

    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        var results = await next(ctx, ct).ConfigureAwait(false);

        if (!ctx.Options.UseRedundancyFilter) return results;

        try
        {
            var stored = await CandidateEmbeddings.FindStoredAsync(VectorStore, results, ctx.Logger, ct)
                .ConfigureAwait(false);
            var filtered = await RedundancyFilter.FilterAsync(results, stored, EmbeddingPurposeOptions, Embedder, ctx.Options.RedundancyThreshold, ct)
                .ConfigureAwait(false);
            return filtered;
        }
        catch (OperationCanceledException) { throw; }
        // A deliberate refusal is not a model failure: it fails the query instead of degrading it (#948),
        // unless it allows degradation, as a spent per-operation call budget does (#1106).
        catch (CallRefusedException refusal) when (!refusal.AllowsDegradation) { throw; }
        catch (Exception ex)
        {
            RagPipelineLog.RedundancyFilteringFailed(ctx.Logger, ctx.Query, ex);
            return results;
        }
    }
}
