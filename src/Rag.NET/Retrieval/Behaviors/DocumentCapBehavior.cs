using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

/// <summary>
/// Limits how many results one document contributes, when
/// <see cref="RetrievalOptions.MaxResultsPerDocument"/> is set.
/// <para>
/// <b>It sits outside every step that re-selects.</b> MMR, the redundancy filter, parent-document
/// retrieval and the reranker each decide again which results survive, so a cap inside one of them
/// would be overruled.
/// </para>
/// <para>
/// <b>It costs those steps nothing extra.</b> The next selecting step fetches a multiple of the
/// <c>TopK</c> it is given. Only raising <c>TopK</c> would multiply twice and make a reranker score
/// nine times <c>TopK</c>. The pool is therefore the count that step fetches without a cap, and the
/// step is told to fetch exactly that.
/// </para>
/// </summary>
[Singleton(As = typeof(DocumentCapBehavior))]
public sealed class DocumentCapBehavior : IRetrievalBehavior
{
    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        if (ctx.Options.MaxResultsPerDocument is not { } maxPerDocument)
            return await next(ctx, ct).ConfigureAwait(false);

        var ranked = await next(ctx with { Options = ForPool(ctx.Options) }, ct).ConfigureAwait(false);
        return ranked.Count == 0 ? ranked : Cap(ranked, ctx.Options.TopK, maxPerDocument);
    }

    private static RetrievalOptions ForPool(RetrievalOptions options)
    {
        var configured = options.UseMmr ? options.MmrCandidateCount : options.CandidateCount;
        var pool = Math.Max(options.TopK, configured ?? options.TopK * 3);

        return options.UseMmr
            ? options with { TopK = pool, MmrCandidateCount = pool, MaxResultsPerDocument = null }
            : options with { TopK = pool, CandidateCount = pool, MaxResultsPerDocument = null };
    }

    private static IReadOnlyList<SearchResult> Cap(IReadOnlyList<SearchResult> ranked, int topK, int maxPerDocument)
    {
        var size = Math.Min(topK, ranked.Count);
        var keep = new bool[ranked.Count];
        var kept = 0;
        var perDocument = new Dictionary<DocumentId, int>();

        for (var i = 0; i < ranked.Count && kept < size; i++)
        {
            var documentId = ranked[i].Chunk.DocumentId;
            var seen = perDocument.GetValueOrDefault(documentId);
            if (seen == maxPerDocument)
                continue;

            perDocument[documentId] = seen + 1;
            keep[i] = true;
            kept++;
        }

        // Too few documents to fill the answer: the best of what was left out takes the open places.
        for (var i = 0; i < ranked.Count && kept < size; i++)
        {
            if (keep[i])
                continue;

            keep[i] = true;
            kept++;
        }

        // Read off in rank order: the context budget and lost-in-the-middle, outside this step, take
        // the first result to be the best.
        var results = new List<SearchResult>(size);
        for (var i = 0; i < ranked.Count; i++)
        {
            if (keep[i])
                results.Add(ranked[i]);
        }

        return results;
    }
}
