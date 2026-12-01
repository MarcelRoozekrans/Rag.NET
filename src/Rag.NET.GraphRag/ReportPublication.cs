using System.Globalization;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>Publishes a generation's community report chunks, in the order the graph store records (#1129).</summary>
/// <remarks>
/// <para>
/// <b>One document id per generation.</b> <see cref="IVectorStore"/> deletes by document id only.
/// With one shared id, two publishers on separate store instances that replace the set out of order
/// could leave the older set stored while the graph store names the newer one as published. Under
/// <c>graphrag://communities/{generation}</c> each set is stored and deleted on its own.
/// </para>
/// <para>
/// <b>Store, mark, retire.</b> A publisher stores its chunks, then marks its generation published,
/// which the graph store refuses once a newer generation is committed. A refused publisher deletes
/// its own chunks. An accepted one deletes the chunks of every older generation the store has not
/// retired, and of the shared id used before generations, and retires them. Either way only the
/// newest generation's chunks are left, whichever publisher finishes last; readers match a chunk to
/// a community only within one generation, so a set that is briefly left over is never mapped.
/// </para>
/// </remarks>
internal static class ReportPublication
{
    /// <summary>The metadata key a report chunk carries its generation under.</summary>
    internal const string GenerationKey = "community_generation";

    /// <summary>The document id a generation's report chunks are stored under.</summary>
    /// <param name="generation">The generation.</param>
    /// <returns>The id.</returns>
    internal static string DocumentIdFor(long generation) =>
        GraphProjectionRebuilder.ReportDocumentId + "/" + generation.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads the generation a report chunk was written for.</summary>
    /// <param name="chunk">The chunk.</param>
    /// <returns>The generation; 0 for a chunk written before generations.</returns>
    internal static long GenerationOf(TextChunk chunk) =>
        chunk.Metadata.TryGetValue(GenerationKey, out var raw)
        && long.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation)
            ? generation
            : 0;

    /// <summary>Gives report chunks their generation's document id and metadata.</summary>
    /// <param name="chunks">The chunks, as embedded before the commit.</param>
    /// <param name="generation">The generation they were committed under.</param>
    /// <returns>The chunks to store.</returns>
    internal static List<EmbeddedChunk> Stamp(List<EmbeddedChunk> chunks, long generation)
    {
        var documentId = new DocumentId(DocumentIdFor(generation));
        var value = generation.ToString(CultureInfo.InvariantCulture);
        return chunks.ConvertAll(chunk => chunk with
        {
            Chunk = chunk.Chunk with
            {
                DocumentId = documentId,
                Metadata = new Dictionary<string, MetadataValue>(chunk.Chunk.Metadata, StringComparer.Ordinal)
                {
                    [GenerationKey] = value,
                },
            },
        });
    }

    /// <summary>Stores a generation's report chunks and retires the older ones.</summary>
    /// <param name="graphStore">The graph store, which keeps a version.</param>
    /// <param name="chunkStore">Where report chunks are stored.</param>
    /// <param name="generation">The generation the chunks belong to.</param>
    /// <param name="chunks">The chunks, already stamped with the generation.</param>
    /// <param name="ct">Cancels the writes.</param>
    /// <returns><see langword="false"/> when a newer generation was committed first.</returns>
    internal static async Task<bool> PublishAsync(
        IGraphStore graphStore, IVectorStore chunkStore, long generation, IReadOnlyList<EmbeddedChunk> chunks, CancellationToken ct)
    {
        if (chunks.Count > 0)
        {
            await chunkStore.StoreAsync(chunks, ct).ConfigureAwait(false);
        }

        if (!await graphStore.MarkReportsPublishedAsync(generation, ct).ConfigureAwait(false))
        {
            await chunkStore.DeleteByDocumentIdAsync(DocumentIdFor(generation), ct).ConfigureAwait(false);
            await graphStore.MarkReportsRetiredAsync([generation], ct).ConfigureAwait(false);
            return false;
        }

        var state = await graphStore.GetReportPublicationAsync(ct).ConfigureAwait(false);
        var older = state is null ? [] : state.Unretired.Where(g => g < generation).ToList();
        foreach (var stale in older)
        {
            await chunkStore.DeleteByDocumentIdAsync(DocumentIdFor(stale), ct).ConfigureAwait(false);
        }

        await chunkStore.DeleteByDocumentIdAsync(GraphProjectionRebuilder.ReportDocumentId, ct).ConfigureAwait(false);
        if (older.Count > 0)
        {
            await graphStore.MarkReportsRetiredAsync(older, ct).ConfigureAwait(false);
        }

        return true;
    }
}
