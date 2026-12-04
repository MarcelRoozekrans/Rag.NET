using NSubstitute;
using Polly;
using Polly.Retry;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Resilience;
using Xunit;

namespace Rag.NET.Tests.Resilience;

public class ResilientVectorStoreMetadataWriteTests
{
    private static readonly Dictionary<string, MetadataValue> Filter =
        new(StringComparer.Ordinal) { ["provider_id"] = "wiki" };

    private static IVectorStore WritableInner()
    {
        var inner = Substitute.For<IVectorStore, IChunkMetadataWritable>();
        ((IChunkMetadataWritable)inner).SupportsMetadataWrite.Returns(true);
        return inner;
    }

    [Fact]
    public async Task CountAndSet_ForwardToAWritableInnerStore()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = WritableInner();
        var writable = (IChunkMetadataWritable)inner;
        writable.CountChunksToSetAsync("allowed_roles", "hr", Filter, true, Arg.Any<CancellationToken>()).Returns(4L);
        writable.SetChunkMetadataAsync("allowed_roles", "hr", Filter, true, Arg.Any<CancellationToken>()).Returns(3L);

        IChunkMetadataWritable decorated = ResilientVectorStore.Create(inner, ResiliencePipeline.Empty);

        Assert.True(decorated.SupportsMetadataWrite);
        Assert.Equal(4L, await decorated.CountChunksToSetAsync("allowed_roles", "hr", Filter, overwrite: true, ct));
        Assert.Equal(3L, await decorated.SetChunkMetadataAsync("allowed_roles", "hr", Filter, overwrite: true, ct));
    }

    [Fact]
    public async Task SetChunkMetadata_RunsThroughThePipeline()
    {
        var ct = TestContext.Current.CancellationToken;
        var inner = WritableInner();
        ((IChunkMetadataWritable)inner).SetChunkMetadataAsync("allowed_roles", "hr", null, false, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<long>(new InvalidOperationException("transient")), Task.FromResult(2L));
        var pipeline = new ResiliencePipelineBuilder()
            .AddRetry(new RetryStrategyOptions { MaxRetryAttempts = 1, Delay = TimeSpan.Zero, UseJitter = false })
            .Build();

        IChunkMetadataWritable decorated = ResilientVectorStore.Create(inner, pipeline);

        Assert.Equal(2L, await decorated.SetChunkMetadataAsync("allowed_roles", "hr", null, false, ct));
    }

    [Fact]
    public async Task InnerStoreWithoutTheCapability_ReportsUnsupportedAndThrows()
    {
        var ct = TestContext.Current.CancellationToken;
        IChunkMetadataWritable decorated = ResilientVectorStore.Create(Substitute.For<IVectorStore>(), ResiliencePipeline.Empty);

        Assert.False(decorated.SupportsMetadataWrite);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            decorated.CountChunksToSetAsync("allowed_roles", "hr", null, false, ct));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            decorated.SetChunkMetadataAsync("allowed_roles", "hr", null, false, ct));
    }
}
