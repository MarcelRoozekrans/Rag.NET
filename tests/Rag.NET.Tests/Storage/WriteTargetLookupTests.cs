using NSubstitute;
using Polly;
using Rag.NET.Abstractions;
using Rag.NET.Models.Options;
using Rag.NET.Resilience;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

/// <summary>Chunks read to be written back come from the store the write reaches (#1104).</summary>
public sealed class WriteTargetLookupTests : IDisposable
{
    private readonly InMemoryVectorStore _first = new();
    private readonly InMemoryVectorStore _second = new();

    public void Dispose()
    {
        _first.Dispose();
        _second.Dispose();
    }

    [Fact]
    public void APlainStore_IsItsOwnTarget() => Assert.Same(_first, IWriteTargetLookup.Of(_first));

    [Fact]
    public void AStoreWithoutLookup_HasNone() => Assert.Null(IWriteTargetLookup.Of(Substitute.For<IVectorStore>()));

    [Fact]
    public void ADecoratorThatCannotSayWhereAFederationWrites_HasNone()
    {
        var decorator = Substitute.For<IVectorStore, IVectorStoreDecorator, IChunkLookup>();
        ((IVectorStoreDecorator)decorator).InnerStoreType.Returns(typeof(FederatedVectorStore));
        ((IChunkLookup)decorator).SupportsLookupOfEveryChunk.Returns(true);

        Assert.Null(IWriteTargetLookup.Of(decorator));

        // Behind another decorator nothing says what the innermost store is.
        ((IVectorStoreDecorator)decorator).InnerStoreType.Returns(typeof(IVectorStoreDecorator));
        Assert.Null(IWriteTargetLookup.Of(decorator));

        ((IVectorStoreDecorator)decorator).InnerStoreType.Returns(typeof(InMemoryVectorStore));
        Assert.Same(decorator, IWriteTargetLookup.Of(decorator));
    }

    [Fact]
    public void AFederation_ReadsItsPrimary_AlsoBehindTheResilienceDecorator()
    {
        var federation = new FederatedVectorStore([_first, _second], new FederatedStoreOptions { PrimaryIndex = 1 });

        Assert.Same(_second, IWriteTargetLookup.Of(federation));
        Assert.Same(_second, IWriteTargetLookup.Of(ResilientVectorStore.Create(federation, ResiliencePipeline.Empty)));
    }
}
