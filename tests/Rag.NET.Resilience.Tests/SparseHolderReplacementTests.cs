using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Ingestion.Behaviors;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Search;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Resilience.Tests;

/// <summary>
/// A replaced document's previous sparse vectors go, whichever way the resilience decorator and a
/// federation over a sparse-capable primary are stacked (#1213). A dense write does not replace a
/// sparse vector on the in-memory store, so writing first would leave the old one searchable.
/// </summary>
public sealed class SparseHolderReplacementTests
{
    private static readonly SparseVector Sparse = new() { Indices = new[] { 7 }, Values = new[] { 1f } };

    private static EmbeddedChunk Embedded(string documentId, int chunkIndex) => new()
    {
        Chunk = new TextChunk { Text = $"{documentId}#{chunkIndex}", DocumentId = new DocumentId(documentId), ChunkIndex = chunkIndex },
        Embedding = new float[] { 0.5f },
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacingADocument_RemovesItsOldSparseVectors(bool resilienceOutside)
    {
        var ct = TestContext.Current.CancellationToken;
        using var primary = new InMemoryVectorStore();
        using var secondary = new InMemoryVectorStore();
        await primary.StoreSparseAsync([(Embedded("custom://set", 0), Sparse)], ct);
        IVectorStore store = resilienceOutside
            ? ResilientVectorStore.Create(
                new FederatedVectorStore([primary, secondary], new FederatedStoreOptions()), Polly.ResiliencePipeline.Empty)
            : new FederatedVectorStore(
                [ResilientVectorStore.Create(primary, Polly.ResiliencePipeline.Empty), secondary], new FederatedStoreOptions());
        var sut = new StorageBehavior { VectorStore = store, Bm25Index = new InMemoryBm25Index() };
        var ctx = new IngestionContext
        {
            Stream = new MemoryStream(),
            Metadata = new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "test.txt" },
        };
        ctx.AdditionalAppendOnlyPurgeIds.Add("custom://set");
        ctx.EmbeddedChunks.Add(Embedded("doc-1", 0));
        ctx.EmbeddedChunks.Add(Embedded("custom://set", 0));

        _ = await sut.HandleAsync(ctx, ct, (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = 0 }));

        Assert.Empty(await primary.SearchSparseAsync(Sparse, new SearchOptions { TopK = 10 }, ct));
    }
}
