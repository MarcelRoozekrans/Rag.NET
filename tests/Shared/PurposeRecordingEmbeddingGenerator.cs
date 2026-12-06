using Microsoft.Extensions.AI;

namespace Rag.NET.Tests.Embeddings;

/// <summary>
/// An embedder that records every call: the inputs and the options instance it received. Each
/// text maps to a deterministic vector from <see cref="VectorFor"/>, so a test can compare a
/// selection made with a purpose against one made without (#888).
/// </summary>
internal sealed class PurposeRecordingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly Lock _gate = new();
    private readonly List<(IReadOnlyList<string> Inputs, EmbeddingGenerationOptions? Options)> _calls = [];

    /// <summary>Maps one text to its vector; defaults to a three-dimensional hash of the text.</summary>
    public Func<string, float[]> VectorFor { get; init; } = DefaultVector;

    public IReadOnlyList<(IReadOnlyList<string> Inputs, EmbeddingGenerationOptions? Options)> Calls
    {
        get { lock (_gate) return [.. _calls]; }
    }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        lock (_gate) _calls.Add((inputs, options));
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
            inputs.Select(t => new Embedding<float>(VectorFor(t)))));
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    private static float[] DefaultVector(string text)
    {
        var h = (uint)StringComparer.Ordinal.GetHashCode(text);
        return [1f + (h & 0xFF), 1f + ((h >> 8) & 0xFF), 1f + ((h >> 16) & 0xFF)];
    }
}
