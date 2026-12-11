namespace Rag.NET.Api.Contracts;

/// <summary><c>IngestionOptions</c> on the wire. A field left out takes the in-process default.</summary>
/// <remarks>
/// <see cref="MaxDegreeOfParallelism"/> and <see cref="StopOnFirstError"/> steer a provider run,
/// <c>IngestFromProviderAsync</c>. The ingest endpoint ingests one document, which ignores them as
/// the in-process <c>IngestAsync</c> does; they are carried so the options arrive whole.
/// </remarks>
public sealed record IngestionOptionsDto
{
    /// <summary>Mirrors <c>IngestionOptions.Overwrite</c>.</summary>
    public bool? Overwrite { get; init; }

    /// <summary>Mirrors <c>IngestionOptions.MaxDegreeOfParallelism</c>.</summary>
    public int? MaxDegreeOfParallelism { get; init; }

    /// <summary>Mirrors <c>IngestionOptions.StopOnFirstError</c>.</summary>
    public bool? StopOnFirstError { get; init; }

    /// <summary>Mirrors <c>IngestionOptions.EmbedBatchSize</c>.</summary>
    public int? EmbedBatchSize { get; init; }

    /// <summary>Mirrors <c>IngestionOptions.MaxConcurrentEmbeddingBatches</c>.</summary>
    public int? MaxConcurrentEmbeddingBatches { get; init; }

    /// <summary>Mirrors <c>IngestionOptions.MaxLlmCalls</c>. Left out keeps the server's registered cap.</summary>
    public int? MaxLlmCalls { get; init; }

    /// <summary>Mirrors <c>IngestionOptions.MaxLlmTokens</c>. Left out keeps the server's registered cap.</summary>
    public int? MaxLlmTokens { get; init; }
}
