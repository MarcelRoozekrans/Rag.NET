using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Logging;
using Rag.NET.Models;
using ZeroAlloc.Inject;

namespace Rag.NET.Retrieval.Behaviors;

[Singleton(As = typeof(ParentDocumentRetrievalBehavior))]
public sealed class ParentDocumentRetrievalBehavior : IRetrievalBehavior
{
    private const int OverFetchMultiplier = 3;
    [Inject(Required = false)] public IParentChunkStore? ParentStore { get; set; }

    public async ValueTask<IReadOnlyList<SearchResult>> HandleAsync(
        RetrievalContext ctx, CancellationToken ct,
        Func<RetrievalContext, CancellationToken, ValueTask<IReadOnlyList<SearchResult>>> next)
    {
        if (!ctx.Options.UseParentDocument || ParentStore is null)
            return await next(ctx, ct).ConfigureAwait(false);

        var childResults = await next(
            ctx with { Options = ctx.Options with { TopK = ctx.Options.TopK * OverFetchMultiplier, UseParentDocument = false } },
            ct).ConfigureAwait(false);

        try
        {
            // The incoming order is the ranking: the reranker's when one ran, the search's otherwise.
            // Sorting by Score here would undo the reranker, which leaves Score alone (#1105). So the
            // first child of a parent is its best one, and the parent takes that child's place.
            var topK = ctx.Options.TopK;
            var seenParents = new HashSet<string>(StringComparer.Ordinal);
            var results = new List<SearchResult>(Math.Min(topK, childResults.Count));

            foreach (var child in childResults)
            {
                if (results.Count >= topK)
                    break;

                if (!child.Chunk.Metadata.TryGetValue(ParentChunkKeyHelper.ParentKeyMetadata, out var parentKeyValue))
                {
                    results.Add(child);
                    continue;
                }

                var parentKey = parentKeyValue.ToString();
                if (seenParents.Add(parentKey))
                    results.Add(ToParent(ParentStore, parentKey, child));
            }

            return results;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            RagPipelineLog.ParentDocumentFailed(ctx.Logger, ctx.Query, ex);

            // At most TopK: the children were over-fetched, and a failure must not widen the request.
            return childResults.Count <= ctx.Options.TopK
                ? childResults
                : childResults.Take(ctx.Options.TopK).ToList().AsReadOnly();
        }
    }

    /// <summary>
    /// The child's result with the parent's text, or the child itself when the store has no such parent.
    /// A compressed text is dropped with the child's text, because it is a view of that text.
    /// </summary>
    private static SearchResult ToParent(IParentChunkStore store, string parentKey, SearchResult child) =>
        ParentChunkKeyHelper.TryParseParentKey(parentKey, out var documentId, out var parentIndex)
        && store.TryGet(documentId, parentIndex, out var parentText)
            ? child with { Chunk = child.Chunk with { Text = parentText! }, CompressedText = null }
            : child;
}
