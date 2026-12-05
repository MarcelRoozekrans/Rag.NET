namespace Rag.NET.Storage;

/// <summary>What <see cref="ChunkMetadataTagger"/> changed, or would change, in each copy.</summary>
/// <param name="StoreChunks">The chunks in the vector store.</param>
/// <param name="KeywordIndexChunks">
/// The chunks in the keyword index, or <see langword="null"/> when the tagger has no keyword index.
/// </param>
public sealed record ChunkMetadataTagResult(long StoreChunks, long? KeywordIndexChunks);
