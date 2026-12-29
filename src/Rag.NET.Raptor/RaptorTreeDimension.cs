using System.Globalization;
using Rag.NET.Models;

namespace Rag.NET.Raptor;

/// <summary>
/// The vector dimension a corpus summary was embedded with, kept in its metadata (#1104).
/// </summary>
/// <remarks>
/// A model can change its output dimension under one name. A document's version stamp records the
/// dimension, but the corpus tree belongs to no document, and a store returns a chunk without its
/// vector. The model itself is in <see cref="ReservedMetadataKeys.EmbeddingModel"/>.
/// </remarks>
internal static class RaptorTreeDimension
{
    /// <summary>The metadata key.</summary>
    internal const string Key = "raptor_embedding_dimension";

    /// <summary>The value written for a dimension.</summary>
    /// <param name="dimension">The vector dimension.</param>
    /// <returns>The value.</returns>
    internal static string Format(int dimension) => dimension.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a summary's dimension.</summary>
    /// <param name="chunk">The summary, as the vector store returned it.</param>
    /// <returns>The dimension, or <see langword="null"/> on a tree stored before it was recorded.</returns>
    internal static int? Read(TextChunk chunk) =>
        chunk.Metadata.TryGetValue(Key, out var raw)
        && int.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dimension)
            ? dimension
            : null;
}
