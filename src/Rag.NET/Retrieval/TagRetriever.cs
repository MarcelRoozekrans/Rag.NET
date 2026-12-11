using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Results;

namespace Rag.NET.Retrieval;

/// <summary>
/// <see cref="IRetriever"/> decorator that automatically injects <c>MetadataFilter</c> entries
/// derived from semantic tag matching. Tag embeddings are populated during ingestion by
/// <see cref="Rag.NET.Ingestion.Behaviors.TagIngestionBehavior"/>.
/// </summary>
public sealed class TagRetriever : IRetriever
{
    private readonly IRetriever _inner;
    private readonly ITagIndex _tagIndex;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _embedder;
    private readonly TagRetrievalOptions _options;
    private readonly ILogger<TagRetriever>? _logger;
    private readonly EmbeddingPurposeOptions? _embeddingPurpose;

    /// <summary>Creates the retriever; it embeds the query without a purpose.</summary>
    public TagRetriever(
        IRetriever inner,
        ITagIndex tagIndex,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        TagRetrievalOptions options,
        ILogger<TagRetriever>? logger = null)
        : this(inner, tagIndex, embedder, embeddingPurpose: null, options, logger)
    {
    }

    /// <summary>Creates the retriever; it embeds the query as <see cref="EmbeddingPurpose.Query"/>.</summary>
    /// <param name="inner">The retriever the filtered query goes to.</param>
    /// <param name="tagIndex">The embedded tag values.</param>
    /// <param name="embedder">The dense embedding generator.</param>
    /// <param name="embeddingPurpose">The purpose hook (#888); without one the call passes no options.</param>
    /// <param name="options">The tag retrieval options.</param>
    /// <param name="logger">The logger, if any.</param>
    public TagRetriever(
        IRetriever inner,
        ITagIndex tagIndex,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        TagRetrievalOptions options,
        ILogger<TagRetriever>? logger)
    {
        _inner   = inner;
        _tagIndex = tagIndex;
        _embedder = embedder;
        _embeddingPurpose = embeddingPurpose;
        _options  = options;
        _logger   = logger;
    }

    public async Task<Result<IReadOnlyList<SearchResult>, RagError>> RetrieveAsync(
        string query,
        RetrievalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var effective = options ?? new RetrievalOptions();

        if (!effective.UseTagRetrieval)
            return await _inner.RetrieveAsync(query, effective, cancellationToken).ConfigureAwait(false);

        RetrievalOptions merged;
        try
        {
            merged = await TryInjectTagFilterAsync(query, effective, cancellationToken).ConfigureAwait(false);
        }
        catch (CallRefusedException ex)
        {
            // A refusal fails the query the way the inner pipeline reports one (#948, #937).
            return Result<IReadOnlyList<SearchResult>, RagError>.Failure(new RagError.CallRefused(ex));
        }

        return await _inner.RetrieveAsync(query, merged, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RetrievalOptions> TryInjectTagFilterAsync(
        string query, RetrievalOptions options, CancellationToken cancellationToken)
    {
        try
        {
            var embeddings = await _embedder
                .EmbedAsync([query], EmbeddingPurpose.Query, _embeddingPurpose, cancellationToken)
                .ConfigureAwait(false);

            var matches = _tagIndex.Search(embeddings[0].Vector, _options.MinScore);
            if (matches.Count == 0)
                return options;

            // Take at most one match per key (highest score — index returns score-desc)
            var injected = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value, _) in matches)
            {
                if (!injected.ContainsKey(key) && injected.Count < _options.TopK)
                    injected[key] = value;
            }

            // Merge into caller's existing MetadataFilter — caller's entries win (TryAdd)
            var filter = options.MetadataFilter is not null
                ? new Dictionary<string, MetadataValue>(options.MetadataFilter, StringComparer.Ordinal)
                : new Dictionary<string, MetadataValue>(StringComparer.Ordinal);

            foreach (var (key, value) in injected)
                filter.TryAdd(key, value);

            return options with { MetadataFilter = filter };
        }
        catch (OperationCanceledException) { throw; }
        // A deliberate refusal is not a model failure: it fails the query instead of degrading it (#948),
        // unless it allows degradation, as a spent per-operation call budget does (#1106).
        catch (CallRefusedException refusal) when (!refusal.AllowsDegradation) { throw; }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Tag filter injection failed; proceeding without tag filter");
            return options;
        }
    }
}
