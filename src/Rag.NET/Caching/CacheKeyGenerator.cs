using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;

namespace Rag.NET.Caching;

/// <summary>
/// Builds the keys of the two retrieval caches. Both hold search results, so a key names every
/// option that changes them. <see cref="RetrievalOptions.Filter"/> is code and has no key: a
/// request with one must skip both caches.
/// </summary>
internal static class CacheKeyGenerator
{
    /// <summary>
    /// The embedding cache's key: the embedded text, and the options the search below that cache
    /// reads. A hybrid search also matches the query's own words, so there the query joins it. With
    /// a purpose hook the purpose and its profile join too, because the same text then yields
    /// another vector per purpose and profile (#888).
    /// </summary>
    internal static string ForEmbedding(string query, RetrievalOptions options, EmbeddingPurposeOptions? embeddingPurpose)
    {
        // The same purposes QueryVectorResolver embeds with: a HyDE override is a document.
        var (textToEmbed, purpose) = options.EmbeddingTextOverride is { } hypothetical
            ? (hypothetical, EmbeddingPurpose.Document)
            : (query, EmbeddingPurpose.Query);

        var sb = new StringBuilder();
        AppendText(sb, textToEmbed);
        AppendText(sb, options.UseHybridSearch ? query : null);
        AppendSearchOptions(sb, options);
        if (embeddingPurpose is null)
            return "rag:embed:" + Hash(sb);

        AppendText(sb, embeddingPurpose.Profile);
        Append(sb, purpose);
        return "rag:embed:purpose:" + Hash(sb);
    }

    /// <summary>The result cache's key: the query and every option the pipeline inside that cache reads.</summary>
    /// <param name="query">The query.</param>
    /// <param name="options">The call's options.</param>
    /// <param name="timeWeighting">
    /// The time weighting by rank that applies to the call. Part of it is registered with the host, and
    /// hosts can share a cache, so all of it is in the key. Without any the key is what it always was.
    /// </param>
    internal static string ForResult(string query, RetrievalOptions options, RankTimeWeighting? timeWeighting = null)
    {
        var sb = new StringBuilder();
        AppendText(sb, query);
        AppendText(sb, options.EmbeddingTextOverride); // self-query rewrites the query outside this cache
        AppendSearchOptions(sb, options);
        Append(sb, options.UseLostInTheMiddleReordering);
        Append(sb, options.UseRedundancyFilter);
        Append(sb, options.RedundancyThreshold);
        Append(sb, options.MaxContextTokens);
        Append(sb, options.UseMmr);
        Append(sb, options.MmrLambda);
        Append(sb, options.MmrCandidateCount);
        Append(sb, options.UseMultiQuery);
        Append(sb, options.UseReranking);
        Append(sb, options.CandidateCount);
        Append(sb, options.UseHyde);
        Append(sb, options.UseAdaptiveRetrieval);
        Append(sb, options.UseCrag);
        Append(sb, options.CragScoreThreshold);
        Append(sb, options.CragFallbackMode);
        Append(sb, options.UseParentDocument);
        Append(sb, options.MaxLlmCalls);
        Append(sb, options.MaxLlmTokens);
        if (timeWeighting is { } weighting)
        {
            Append(sb, weighting.DecayRate);
            Append(sb, weighting.RankK);
            foreach (var key in weighting.FallbackMetadataKeys)
                AppendText(sb, key);
        }

        return "rag:result:" + Hash(sb);
    }

    /// <summary>
    /// Adds the active embedding model to <paramref name="key"/> when
    /// <see cref="EmbeddingVersioningOptions.SearchActiveModelOnly"/> is on, so results of the model
    /// before a switch do not answer a request after it (#1104). With the option off the key is
    /// unchanged and existing entries stay valid.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the model has no identity: nothing may be read from the cache,
    /// and the search reports what is wrong.
    /// </returns>
    internal static bool TryAddActiveModel(
        string key,
        EmbeddingVersioningOptions? versioning,
        IEmbeddingGenerator<string, Embedding<float>>? embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        out string keyWithModel)
    {
        keyWithModel = key;
        if (!ActiveModelFilter.IsOn(versioning))
            return true;

        if (EmbeddingModelIdentity.Resolve(embedder, versioning, embeddingPurpose) is not { } model)
            return false;

        keyWithModel = key + ":model:" + Hash(new StringBuilder(model));
        return true;
    }

    private static void AppendSearchOptions(StringBuilder sb, RetrievalOptions options)
    {
        Append(sb, options.TopK);
        Append(sb, options.MinScore);
        Append(sb, options.UseHybridSearch);
        Append(sb, options.UseSparseSearch);
        Append(sb, options.EnsembleOptions?.DenseWeight);
        Append(sb, options.EnsembleOptions?.Bm25Weight);
        Append(sb, options.EnsembleOptions?.SparseWeight);
        Append(sb, options.EnsembleOptions?.K);

        // An empty filter filters nothing, like none.
        Append(sb, options.MetadataFilter?.Count ?? 0);
        if (options.MetadataFilter is not { Count: > 0 } filter)
            return;

        foreach (var (key, value) in filter.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            // Kind is part of the key: a Number 3 and a String "3" filter must not share
            // a cache entry — they match different chunks.
            AppendText(sb, key);
            Append(sb, value.Kind);
            AppendText(sb, value.ToString());
        }
    }

    private static void Append<T>(StringBuilder sb, T value) =>
        sb.Append(CultureInfo.InvariantCulture, $"|{value}");

    /// <summary>Appends free text with its length, so no text can pass for the parts after it.</summary>
    private static void AppendText(StringBuilder sb, string? text) =>
        sb.Append(CultureInfo.InvariantCulture, $"|{text?.Length ?? -1}:{text}");

    private static string Hash(StringBuilder input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input.ToString()));
        return Convert.ToHexStringLower(bytes);
    }
}
