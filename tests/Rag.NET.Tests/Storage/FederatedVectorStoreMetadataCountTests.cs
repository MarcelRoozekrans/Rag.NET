using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

public class FederatedVectorStoreMetadataCountTests
{
    private static async Task<InMemoryVectorStore> StoreWithUntagged(int untagged, CancellationToken ct)
    {
        var store = new InMemoryVectorStore();
        var chunks = new List<EmbeddedChunk>();
        for (var i = 0; i < untagged; i++)
        {
            chunks.Add(new EmbeddedChunk
            {
                Chunk = new TextChunk { Text = "t", DocumentId = new DocumentId("d"), ChunkIndex = i },
                Embedding = new float[] { 1f },
            });
        }
        await store.StoreAsync(chunks, ct);
        return store;
    }

    [Fact]
    public async Task CountChunksMissingKey_SumsEveryStore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var a = await StoreWithUntagged(2, ct);
        using var b = await StoreWithUntagged(3, ct);
        var federated = new FederatedVectorStore([a, b], new FederatedStoreOptions());

        Assert.True(federated.SupportsMetadataCount);
        Assert.Equal(5L, await federated.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_OneStoreWithoutTheCapability_ReportsUnsupportedAndThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var a = await StoreWithUntagged(2, ct);
        var federated = new FederatedVectorStore([a, Substitute.For<IVectorStore>()], new FederatedStoreOptions());

        Assert.False(federated.SupportsMetadataCount);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            federated.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }
}
