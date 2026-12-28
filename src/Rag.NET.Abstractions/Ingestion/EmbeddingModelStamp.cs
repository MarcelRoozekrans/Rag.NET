using Rag.NET.Models;

namespace Rag.NET.Ingestion;

/// <summary>
/// Writes <see cref="ReservedMetadataKeys.EmbeddingModel"/> on the chunks handed to a vector store
/// (#1104).
/// </summary>
/// <remarks>
/// Always on a copy. The data manager and the keyword index share the chunk with the ingest and
/// must not carry the model: keyword search finds chunks of every model.
/// </remarks>
internal static class EmbeddingModelStamp
{
    /// <summary>
    /// Copies of <paramref name="chunks"/> that name <paramref name="modelId"/>, replacing a stamp
    /// they came with, or the chunks themselves when there is no identity to write.
    /// </summary>
    /// <param name="chunks">The chunks to store.</param>
    /// <param name="modelId">The identity of the model that embedded them, or <see langword="null"/>.</param>
    /// <returns>The chunks to hand to the vector store, in the same order.</returns>
    internal static IReadOnlyList<EmbeddedChunk> Apply(IReadOnlyList<EmbeddedChunk> chunks, string? modelId)
    {
        if (modelId is null || chunks.Count == 0)
            return chunks;

        var stamped = new EmbeddedChunk[chunks.Count];
        for (var i = 0; i < stamped.Length; i++)
        {
            var chunk = chunks[i];
            stamped[i] = chunk with
            {
                Chunk = chunk.Chunk with
                {
                    Metadata = new Dictionary<string, MetadataValue>(chunk.Chunk.Metadata, StringComparer.Ordinal)
                    {
                        [ReservedMetadataKeys.EmbeddingModel] = modelId,
                    },
                },
            };
        }

        return stamped;
    }

    /// <summary>Whether a stored chunk names the model that embedded it.</summary>
    /// <param name="chunk">The chunk, as the vector store returned it.</param>
    /// <returns>Whether it carries the key.</returns>
    internal static bool IsStamped(TextChunk chunk) => chunk.Metadata.ContainsKey(ReservedMetadataKeys.EmbeddingModel);
}
