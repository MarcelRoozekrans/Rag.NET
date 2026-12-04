using NSubstitute;
using Polly;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Resilience;
using Xunit;

namespace Rag.NET.Tests.Resilience;

public class ResilientVectorStoreMetadataCountTests
{
    [Fact]
    public async Task CountChunksMissingKey_ForwardsToACountableInnerStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = Substitute.For<IVectorStore, IChunkMetadataCountable>();
        var filter = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["source"] = "wiki" };
        ((IChunkMetadataCountable)inner).SupportsMetadataCount.Returns(true);
        ((IChunkMetadataCountable)inner).CountChunksMissingKeyAsync("allowed_roles", filter, Arg.Any<CancellationToken>())
            .Returns(7L);

        IChunkMetadataCountable decorated = ResilientVectorStore.Create(inner, ResiliencePipeline.Empty);

        Assert.True(decorated.SupportsMetadataCount);
        Assert.Equal(7L, await decorated.CountChunksMissingKeyAsync("allowed_roles", filter, ct));
    }

    [Fact]
    public async Task CountChunksMissingKey_InnerStoreWithoutTheCapability_ReportsUnsupportedAndThrows()
    {
        IChunkMetadataCountable decorated = ResilientVectorStore.Create(Substitute.For<IVectorStore>(), ResiliencePipeline.Empty);

        Assert.False(decorated.SupportsMetadataCount);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            decorated.CountChunksMissingKeyAsync("allowed_roles", null, TestContext.Current.CancellationToken));
    }
}
