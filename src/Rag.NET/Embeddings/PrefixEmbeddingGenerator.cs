using Microsoft.Extensions.AI;
using Rag.NET.Models;

namespace Rag.NET.Embeddings;

/// <summary>
/// Prepends a query prefix or a document prefix to each input, for embedding models that expect
/// one, such as e5 (<c>query: </c> and <c>passage: </c>) (#888). It reads the purpose that
/// <see cref="PurposeHook"/> puts in <see cref="EmbeddingGenerationOptions.AdditionalProperties"/>
/// under <see cref="PurposeKey"/>, so register both:
/// <code>
/// rag.UseEmbeddingPurpose("e5-prefix", PrefixEmbeddingGenerator.PurposeHook);
/// </code>
/// and wrap the registered generator in this decorator. It works with any inner generator, local or
/// remote, including <c>OnnxEmbeddingGenerator</c>.
/// </summary>
/// <remarks>
/// <para>
/// The inner generator receives a copy of the options without <see cref="PurposeKey"/>, or no
/// options when the key was all they held, so the key never reaches a provider and the caller's
/// instance is not changed. A call without the key passes through unchanged, inputs and options
/// alike.
/// </para>
/// <para>
/// Without this decorator in the chain, the key reaches the provider's adapter as an unknown
/// additional property. Register the hook only together with the decorator.
/// </para>
/// </remarks>
public sealed class PrefixEmbeddingGenerator : DelegatingEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>
    /// The <see cref="EmbeddingGenerationOptions.AdditionalProperties"/> key that carries the
    /// <see cref="EmbeddingPurpose"/> from <see cref="PurposeHook"/> to this decorator.
    /// </summary>
    public const string PurposeKey = "ragnet.embedding_purpose";

    private static readonly EmbeddingGenerationOptions QueryOptions = OptionsFor(EmbeddingPurpose.Query);
    private static readonly EmbeddingGenerationOptions DocumentOptions = OptionsFor(EmbeddingPurpose.Document);

    private readonly string _queryPrefix;
    private readonly string _documentPrefix;

    /// <summary>Wraps <paramref name="innerGenerator"/>.</summary>
    /// <param name="innerGenerator">The generator that embeds the prefixed inputs.</param>
    /// <param name="queryPrefix">Prepended to inputs embedded as <see cref="EmbeddingPurpose.Query"/>.</param>
    /// <param name="documentPrefix">
    /// Prepended to inputs embedded as <see cref="EmbeddingPurpose.Document"/>; may be empty for a
    /// model that prefixes only queries.
    /// </param>
    public PrefixEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> innerGenerator,
        string queryPrefix,
        string documentPrefix)
        : base(innerGenerator)
    {
        ArgumentNullException.ThrowIfNull(queryPrefix);
        ArgumentNullException.ThrowIfNull(documentPrefix);
        _queryPrefix = queryPrefix;
        _documentPrefix = documentPrefix;
    }

    /// <summary>
    /// The preset hook for <c>UseEmbeddingPurpose</c>: one cached options instance per purpose,
    /// carrying the purpose under <see cref="PurposeKey"/>.
    /// </summary>
    /// <param name="purpose">The purpose of the call.</param>
    /// <returns>The cached options for <paramref name="purpose"/>.</returns>
    public static EmbeddingGenerationOptions? PurposeHook(EmbeddingPurpose purpose) =>
        purpose == EmbeddingPurpose.Query ? QueryOptions : DocumentOptions;

    /// <inheritdoc />
    public override Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);

        if (options?.AdditionalProperties is not { } properties
            || !properties.TryGetValue(PurposeKey, out var value)
            || value is not EmbeddingPurpose purpose)
        {
            return base.GenerateAsync(values, options, cancellationToken);
        }

        var prefix = purpose == EmbeddingPurpose.Query ? _queryPrefix : _documentPrefix;
        var prefixed = values.Select(v => prefix + v).ToList();

        var forwarded = options.Clone();
        forwarded.AdditionalProperties!.Remove(PurposeKey);
        if (forwarded.AdditionalProperties.Count == 0)
            forwarded.AdditionalProperties = null;

        return base.GenerateAsync(prefixed, IsEmpty(forwarded) ? null : forwarded, cancellationToken);
    }

    /// <summary>
    /// True when the copy holds nothing once the key is gone: the inner generator then gets no
    /// options, the call it would get without a hook. A derived options type may carry settings of
    /// its own, so it is never treated as empty.
    /// </summary>
    private static bool IsEmpty(EmbeddingGenerationOptions options) =>
        options.GetType() == typeof(EmbeddingGenerationOptions)
        && options.AdditionalProperties is null
        && options.Dimensions is null
        && options.ModelId is null
        && options.RawRepresentationFactory is null;

    private static EmbeddingGenerationOptions OptionsFor(EmbeddingPurpose purpose) => new()
    {
        AdditionalProperties = new AdditionalPropertiesDictionary { [PurposeKey] = purpose },
    };
}
