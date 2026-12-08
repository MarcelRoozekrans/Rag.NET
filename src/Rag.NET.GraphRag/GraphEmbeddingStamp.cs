using System.Globalization;
using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>
/// The embedding model and dimension a community report chunk was embedded with, kept in its
/// metadata (#1189).
/// </summary>
/// <remarks>
/// Report sets belong to no document, so no document's version stamp describes them. Detection
/// writes these keys on every report chunk, and <see cref="GraphChunkReembedder"/> compares them
/// with the run's model to decide whether a set is stale. A set published before this release
/// carries neither key, and counts as unstamped.
/// </remarks>
internal static class GraphEmbeddingStamp
{
    /// <summary>The metadata key holding the model identity.</summary>
    internal const string ModelKey = "graph_embedding_model";

    /// <summary>The metadata key holding the vector dimension.</summary>
    internal const string DimensionKey = "graph_embedding_dimension";

    /// <summary>Returns a copy of the metadata with the stamp added.</summary>
    /// <param name="metadata">The chunk's metadata.</param>
    /// <param name="modelId">The model identity.</param>
    /// <param name="dimension">The vector dimension.</param>
    /// <returns>The stamped metadata.</returns>
    internal static Dictionary<string, MetadataValue> With(
        IDictionary<string, MetadataValue> metadata, string modelId, int dimension) =>
        new(metadata, StringComparer.Ordinal)
        {
            [ModelKey] = modelId,
            [DimensionKey] = dimension.ToString(CultureInfo.InvariantCulture),
        };

    /// <summary>Reads a chunk's stamp.</summary>
    /// <param name="chunk">The chunk.</param>
    /// <param name="modelId">The model identity.</param>
    /// <param name="dimension">The vector dimension.</param>
    /// <returns>Whether the chunk carries both keys.</returns>
    internal static bool TryRead(TextChunk chunk, out string modelId, out int dimension)
    {
        modelId = string.Empty;
        dimension = 0;
        if (!chunk.Metadata.TryGetValue(ModelKey, out var model)
            || !chunk.Metadata.TryGetValue(DimensionKey, out var raw)
            || !int.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out dimension))
        {
            return false;
        }

        modelId = model.ToString();
        return true;
    }
}
