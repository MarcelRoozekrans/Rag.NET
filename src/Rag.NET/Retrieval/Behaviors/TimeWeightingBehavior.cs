using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

/// <summary>
/// Time weighting by rank: asks the steps inside it for more results than the call returns, weighs each
/// one's place in the ranking by its age, and returns the best
/// <see cref="Rag.NET.Models.Options.RetrievalOptions.TopK"/> (#1105).
/// </summary>
/// <remarks>
/// <para>
/// Runs for a call that sets <see cref="Rag.NET.Models.Options.RetrievalOptions.TimeWeightingHalfLife"/>, or
/// when <c>UseTimeWeighting</c> is registered with <see cref="TimeWeightingMode.Rank"/>. Otherwise it passes the call through.
/// <see cref="TimeWeightingMode.Score"/> is <see cref="TimeWeightedRetriever"/>.
/// </para>
/// <para>
/// It sits outside every step that selects results again, such as <see cref="MmrBehavior"/>, because each of
/// those would overrule it. It changes the order of the list only, not the scores.
/// </para>
/// </remarks>
[Singleton(As = typeof(TimeWeightingBehavior))]
public sealed class TimeWeightingBehavior : IRetrievalBehavior
{
    /// <summary>How many results per returned one a selecting step asks for by default.</summary>
    private const int OverFetchMultiplier = 3;

    /// <summary>What <c>UseTimeWeighting</c> registered, if anything.</summary>
    [Inject(Required = false)] public TimeWeightedOptions? Registered { get; set; }

    /// <summary>Tells whether parent documents run, which over-fetch between this step and the reranker.</summary>
    [Inject(Required = false)] public IParentChunkStore? ParentStore { get; set; }

    /// <summary>The clock; the system's when none is registered.</summary>
    [Inject(Required = false)] public TimeProvider? Clock { get; set; }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        if (RankTimeWeighting.For(ctx.Options, Registered) is not { } weighting)
            return await next(ctx, ct).ConfigureAwait(false);

        var pool = await next(ctx with { Options = ForThePool(ctx.Options) }, ct).ConfigureAwait(false);
        var now = (Clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        return weighting.Apply(pool, ctx.Options.TopK, now, ctx.Logger);
    }

    /// <summary>
    /// The options that fetch the pool. <c>TopK</c> becomes the size of the pool, and the default candidate
    /// counts, which are multiples of <c>TopK</c>, become what they are without this step. So neither MMR
    /// nor the reranker looks at more candidates than it does otherwise. A count the caller set stays.
    /// </summary>
    private RetrievalOptions ForThePool(RetrievalOptions options)
    {
        var requested = options.UseMmr ? options.MmrCandidateCount : options.CandidateCount;
        var pool = Math.Max(options.TopK, requested ?? Multiply(options.TopK, OverFetchMultiplier));
        var fetched = options with { TopK = pool, UseTimeWeighting = false, TimeWeightingHalfLife = null };

        // With MMR on, the steps inside it are told the same TopK as without this step.
        if (options.UseMmr)
            return fetched with { MmrCandidateCount = options.MmrCandidateCount ?? pool };

        // Parent documents ask the reranker for a multiple of TopK, and it then takes a multiple of that.
        var parents = options.UseParentDocument && ParentStore is not null;
        return fetched with
        {
            CandidateCount = options.CandidateCount ?? (parents ? Multiply(pool, OverFetchMultiplier) : pool),
        };
    }

    private static int Multiply(int count, int factor) => (int)Math.Min(int.MaxValue, (long)count * factor);
}
