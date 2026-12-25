using Microsoft.Extensions.AI;
using Rag.NET.Abstractions;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.PostRetrieval;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

[Singleton(As = typeof(MmrBehavior))]
public sealed class MmrBehavior : IRetrievalBehavior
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
        if (!ctx.Options.UseMmr)
            return await next(ctx, ct).ConfigureAwait(false);

        var candidateCount = ctx.Options.MmrCandidateCount ?? ctx.Options.TopK * 3;
        if (candidateCount < ctx.Options.TopK)
            RagPipelineLog.MmrCandidateCountLessThanTopK(ctx.Logger, candidateCount, ctx.Options.TopK);

        var candidates = await next(ctx with { Options = ctx.Options with { TopK = candidateCount, UseMmr = false } }, ct)
            .ConfigureAwait(false);

        if (candidates.Count == 0) return candidates;

        try
        {
            var stored = await CandidateEmbeddings.FindStoredAsync(VectorStore, candidates, ctx.Logger, ct)
                .ConfigureAwait(false);
            var selected = await MmrSelector.SelectAsync(
                ctx.Query, candidates, stored, EmbeddingPurposeOptions, Embedder,
                topK: ctx.Options.TopK,
                lambda: ctx.Options.MmrLambda,
                ct).ConfigureAwait(false);

            return selected;
        }
        catch (OperationCanceledException) { throw; }
        // A deliberate refusal is not a model failure: it fails the query instead of degrading it (#948),
        // unless it allows degradation, as a spent per-operation call budget does (#1106).
        catch (CallRefusedException refusal) when (!refusal.AllowsDegradation) { throw; }
        catch (Exception ex)
        {
            RagPipelineLog.MmrSelectionFailed(ctx.Logger, ctx.Query, ex);

            // The fallback still answers at most TopK, as a successful selection does.
            return candidates.Count <= ctx.Options.TopK
                ? candidates
                : candidates.Take(ctx.Options.TopK).ToList().AsReadOnly();
        }
    }
}
