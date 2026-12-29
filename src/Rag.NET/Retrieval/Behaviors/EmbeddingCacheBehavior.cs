using System.Runtime.ExceptionServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Hybrid;
using Rag.NET.Caching;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

[Singleton(As = typeof(EmbeddingCacheBehavior))]
public sealed class EmbeddingCacheBehavior : IRetrievalBehavior
{
    [Inject(Required = false)] public HybridCache? Cache { get; set; }
    [Inject(Required = false)] public CachingOptions? CachingOptions { get; set; }
    /// <summary>The purpose hook; with one, the key tells a query from a HyDE override (#888).</summary>
    [Inject(Required = false)] public EmbeddingPurposeOptions? EmbeddingPurposeOptions { get; set; }
    /// <summary>With <c>SearchActiveModelOnly</c> on, the active model is part of the key (#1104).</summary>
    [Inject(Required = false)] public EmbeddingVersioningOptions? VersioningOptions { get; set; }
    /// <summary>Names the active model.</summary>
    [Inject(Required = false)] public IEmbeddingGenerator<string, Embedding<float>>? Embedder { get; set; }

    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        // EmbeddingOverride carries an already-computed vector — there is no text key to
        // cache under, so the cache is bypassed entirely.
        if (!ctx.Options.UseCacheEmbedding || Cache is null || CachingOptions is null
            || ctx.Options.EmbeddingOverride is { IsEmpty: false })
        {
            return await next(ctx, ct).ConfigureAwait(false);
        }

        // The same purposes QueryVectorResolver embeds with: a HyDE override is a document.
        var (textToEmbed, purpose) = ctx.Options.EmbeddingTextOverride is { } hypothetical
            ? (hypothetical, EmbeddingPurpose.Document)
            : (ctx.Query, EmbeddingPurpose.Query);
        if (!CacheKeyGenerator.TryAddActiveModel(
                CacheKeyGenerator.ForEmbedding(textToEmbed, purpose, EmbeddingPurposeOptions),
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
                new HybridCacheEntryOptions { Expiration = CachingOptions.EmbeddingTtl },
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
            RagPipelineLog.EmbeddingCacheFailed(ctx.Logger, ctx.Query, ex);
            return await next(ctx, ct).ConfigureAwait(false);
        }
    }
}
