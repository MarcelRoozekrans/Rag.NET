using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Hybrid;
using Rag.NET.Abstractions;
using Rag.NET.Caching;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

[Singleton(As = typeof(ResultCacheBehavior))]
public sealed class ResultCacheBehavior : IRetrievalBehavior
{
    [Inject(Required = false)] public HybridCache? Cache { get; set; }
    [Inject(Required = false)] public CachingOptions? CachingOptions { get; set; }
    /// <summary>With <c>SearchActiveModelOnly</c> on, the active model is part of the key (#1104).</summary>
    [Inject(Required = false)] public EmbeddingVersioningOptions? VersioningOptions { get; set; }
    /// <summary>Names the active model.</summary>
    [Inject(Required = false)] public IEmbeddingGenerator<string, Embedding<float>>? Embedder { get; set; }
    /// <summary>The purpose hook, whose profile is part of the model's identity.</summary>
    [Inject(Required = false)] public EmbeddingPurposeOptions? EmbeddingPurposeOptions { get; set; }
    /// <summary>For a call that is weighted by rank, the values it uses are part of the key (#1105).</summary>
    [Inject(Required = false)] public TimeWeightedOptions? TimeWeighting { get; set; }

    /// <summary>
    /// The guards that run inside this cache. What they let through can depend on the caller, which
    /// no key names, so with any of them registered nothing is cached here.
    /// </summary>
    [Inject] public IEnumerable<IRetrievalGuard> Guards { get; set; } = [];

    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        // A specification filter is code, which no key can name either.
        if (!ctx.Options.UseCacheResult || Cache is null || CachingOptions is null
            || ctx.Options.Filter is not null || Guards.Any())
            return await next(ctx, ct).ConfigureAwait(false);

        if (!CacheKeyGenerator.TryAddActiveModel(
                CacheKeyGenerator.ForResult(ctx.Query, ctx.Options, RankTimeWeighting.For(ctx.Options, TimeWeighting)),
                VersioningOptions, Embedder, EmbeddingPurposeOptions, out var cacheKey))
        {
            return await next(ctx, ct).ConfigureAwait(false);
        }

        try
        {
            var results = await Cache.GetOrCreateAsync(
                cacheKey,
                async ct2 =>
                {
                    IReadOnlyList<SearchResult> inner;
                    try
                    {
                        inner = await next(ctx, ct2).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new InnerPipelineException(ex);
                    }

                    return inner as List<SearchResult> ?? inner.ToList();
                },
                new HybridCacheEntryOptions { Expiration = CachingOptions.ResultTtl },
                cancellationToken: ct).ConfigureAwait(false);

            return results ?? [];
        }
        catch (OperationCanceledException) { throw; }
        // The pipeline failed, not the cache: rethrow its exception rather than run it again.
        catch (InnerPipelineException wrapped)
        {
            ExceptionDispatchInfo.Throw(wrapped.InnerException!);
            throw;
        }
        catch (Exception ex)
        {
            RagPipelineLog.ResultCacheFailed(ctx.Logger, ctx.Query, ex);
            return await next(ctx, ct).ConfigureAwait(false);
        }
    }
}
