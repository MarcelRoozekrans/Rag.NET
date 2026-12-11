namespace Rag.NET.Api.Contracts;

public sealed record IngestRequest
{
    public required string Content { get; init; }
    public string? DocumentId { get; init; }
    public string? FileName { get; init; }
    public string? ContentType { get; init; }
    public IDictionary<string, string>? Tags { get; init; }

    /// <summary>
    /// The per-call options, mirroring <c>IngestionOptions</c>. <see langword="null"/>, and every
    /// field left out, means the in-process pipeline's default.
    /// </summary>
    public IngestionOptionsDto? Options { get; init; }
}
