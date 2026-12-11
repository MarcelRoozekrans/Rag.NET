namespace Rag.NET.Graph;

/// <summary>One entity a document contributed to the graph, as that document wrote it (#1197).</summary>
/// <remarks>
/// A merged entity has one row but a contribution per document, so this answers what a document
/// wrote where <see cref="GraphEntity.SourceDocumentId"/>, which names only the last writer, cannot.
/// </remarks>
/// <param name="EntityName">The entity's name.</param>
/// <param name="Type">The entity type this document gave it, or <see langword="null"/> when unknown.</param>
public sealed record GraphContribution(string EntityName, string? Type);
