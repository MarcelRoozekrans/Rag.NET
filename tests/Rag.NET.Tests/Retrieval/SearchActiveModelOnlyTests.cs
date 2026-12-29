using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Retrieval;

/// <summary>
/// <see cref="EmbeddingVersioningOptions.SearchActiveModelOnly"/> keeps chunks of another embedding
/// model out of dense search, through the whole pipeline as <c>AddRagNet</c> builds it (#1104).
/// </summary>
public sealed class SearchActiveModelOnlyTests : IDisposable
{
    private const string OldModel = "onnx/bge-small";
    private const string NewModel = "onnx/bge-small-fp32";
    private const string Question = "invoice";

    private readonly NamedEmbedder _embedder = new() { ModelId = OldModel };
    private readonly EmbeddingVersioningOptions _options = new() { SearchActiveModelOnly = true };
    private readonly InMemoryVectorStore _store = new();
    private readonly MemoryVersions _versions = new();
    private readonly Dictionary<string, IReadOnlyList<TextChunk>> _chunks = new(StringComparer.Ordinal);

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task AChunkOfAnotherModel_LeavesDenseResults_StaysInKeywordResults_AndReturnsAfterTheReindex()
    {
        await using var sp = Build();
        await IngestAsync(sp, "old");
        _embedder.ModelId = NewModel;
        await IngestAsync(sp, "new");

        Assert.Equal(["new"], await SearchAsync(sp, new RetrievalOptions()));
        Assert.Equal(["new", "old"], await SearchAsync(sp, new RetrievalOptions { UseHybridSearch = true }));

        var run = await sp.GetRequiredService<IRagPipeline>()
            .ReindexStaleAsync(sp, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["old"], run.Reindexed);
        Assert.Equal(["new", "old"], await SearchAsync(sp, new RetrievalOptions()));
    }

    [Fact]
    public async Task AChunkWithoutAModel_IsNotADenseResult()
    {
        await _store.StoreAsync([Unstamped("before")], TestContext.Current.CancellationToken);
        await using var sp = Build();
        await IngestAsync(sp, "after");

        Assert.Equal(["after"], await SearchAsync(sp, new RetrievalOptions()));
    }

    [Fact]
    public async Task WithTheOptionOff_ChunksOfEveryModelAreFound()
    {
        _options.SearchActiveModelOnly = false;
        await _store.StoreAsync([Unstamped("before")], TestContext.Current.CancellationToken);
        await using var sp = Build();
        await IngestAsync(sp, "old");
        _embedder.ModelId = NewModel;

        Assert.Equal(["before", "old"], await SearchAsync(sp, new RetrievalOptions()));
    }

    [Theory]
    [InlineData(OldModel, false, 0)]
    [InlineData(OldModel, true, 0)]
    [InlineData(NewModel, false, 1)]
    public async Task ARequestsOwnFilterOnTheModel_IsCombinedWithIt(string asked, bool hybrid, int expected)
    {
        await using var sp = Build();
        await IngestAsync(sp, "old");
        _embedder.ModelId = NewModel;
        await IngestAsync(sp, "new");

        var found = await SearchAsync(
            sp, new RetrievalOptions { UseHybridSearch = hybrid, MetadataFilter = Filter("embedding_model", asked) });

        Assert.Equal(expected, found.Count);
    }

    [Fact]
    public async Task ARequestsOtherFilters_StillApply_AndAreNotChanged()
    {
        await using var sp = Build();
        await IngestAsync(sp, "a");
        await IngestAsync(sp, "b");
        var filter = Filter("document_id", "a");

        Assert.Equal(["a"], await SearchAsync(sp, new RetrievalOptions { MetadataFilter = filter }));
        Assert.Equal("document_id", Assert.Single(filter).Key);
    }

    /// <remarks>
    /// Multi-query and deep research skip a search that fails, which would report an unresolvable
    /// model as "nothing found".
    /// </remarks>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task WithoutAResolvableModel_TheSearchFails_AndNamesTheOption(bool hybrid, bool multiQuery, bool cached)
    {
        _embedder.ModelId = null;
        await using var sp = Build(services =>
        {
            if (multiQuery)
                services.AddSingleton(Substitute.For<IQueryExpander>());
        }, cached);

        var result = await sp.GetRequiredService<IRetriever>().RetrieveAsync(
            Question, new RetrievalOptions { UseHybridSearch = hybrid }, TestContext.Current.CancellationToken);

        var failure = Assert.IsType<RagError.StorageFailed>(result.Error);
        Assert.Contains("EmbeddingVersioningOptions.ModelId", failure.Inner.Message, StringComparison.Ordinal);
        Assert.Equal(0, _embedder.Calls);
    }

    /// <remarks>As Weaviate does for a property that compares words, and Redis for a key that is not declared.</remarks>
    [Fact]
    public async Task AStoreThatCannotFilterOnTheModel_FailsTheSearch_AlsoWithMultiQuery()
    {
        var store = Substitute.For<IVectorStore>();
        store.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<SearchResult>>(_ => throw new ActiveModelFilterException("recreate the class"));
        await using var sp = Build(services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(Substitute.For<IQueryExpander>());
        });

        var result = await sp.GetRequiredService<IRetriever>().RetrieveAsync(
            Question, new RetrievalOptions(), TestContext.Current.CancellationToken);

        Assert.Equal("recreate the class", Assert.IsType<RagError.StorageFailed>(result.Error).Inner.Message);
    }

    /// <remarks>A host with the option off can share the cache with one that has it on.</remarks>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WithoutAResolvableModel_AnAnswerCachedWithoutTheFilter_IsNotReturned(bool embeddingCache, bool resultCache)
    {
        var options = new RetrievalOptions { UseCacheEmbedding = embeddingCache, UseCacheResult = resultCache };
        _options.SearchActiveModelOnly = false;
        await using var sp = Build(cached: true);
        await IngestAsync(sp, "old");
        Assert.Equal(["old"], await SearchAsync(sp, options));

        _options.SearchActiveModelOnly = true;
        _embedder.ModelId = null;
        var result = await sp.GetRequiredService<IRetriever>().RetrieveAsync(
            Question, options, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task WithTheOptionOff_AnUnresolvableModelChangesNothing()
    {
        _options.SearchActiveModelOnly = false;
        _embedder.ModelId = null;
        await _store.StoreAsync([Unstamped("before")], TestContext.Current.CancellationToken);
        await using var sp = Build();

        Assert.Equal(["before"], await SearchAsync(sp, new RetrievalOptions()));
    }

    /// <remarks>Both caches hold results, and a shared one outlives the switch of model.</remarks>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ResultsCachedUnderAnotherModel_AreNotReturned(bool embeddingCache, bool resultCache)
    {
        var options = new RetrievalOptions { UseCacheEmbedding = embeddingCache, UseCacheResult = resultCache };
        await using var sp = Build(cached: true);
        await IngestAsync(sp, "old");
        Assert.Equal(["old"], await SearchAsync(sp, options));

        _embedder.ModelId = NewModel;

        Assert.Empty(await SearchAsync(sp, options));
    }

    [Fact]
    public async Task ACachedHybridAnswer_IsNotReturnedToADenseSearch()
    {
        await using var sp = Build(cached: true);
        await IngestAsync(sp, "old");
        _embedder.ModelId = NewModel;

        Assert.Equal(["old"], await SearchAsync(sp, new RetrievalOptions { UseHybridSearch = true }));
        Assert.Empty(await SearchAsync(sp, new RetrievalOptions()));
    }

    [Theory]
    [InlineData(NewModel, "new")]
    [InlineData(OldModel, null)]
    [InlineData(null, "new")]
    public async Task AStoresOwnHybridQuery_GetsTheSameFilter(string? asked, string? expected)
    {
        var native = new NativeHybridStore();
        await using var sp = Build(services => services.AddSingleton<IVectorStore>(native));
        _embedder.ModelId = NewModel;

        var found = await SearchAsync(sp, new RetrievalOptions
        {
            UseHybridSearch = true,
            MetadataFilter = asked is null ? null : Filter("embedding_model", asked),
        });

        Assert.Equal(expected is null ? [] : [expected], found);
        if (expected is not null)
            Assert.Equal<MetadataValue>(NewModel, native.Filter!["embedding_model"]);
    }

    private ServiceProvider Build(Action<IServiceCollection>? configure = null, bool cached = false)
    {
        var manager = Substitute.For<IRagDataManager>();
        manager.When(m => m.Add(Arg.Any<DocumentMetadata>(), Arg.Any<IReadOnlyList<TextChunk>>()))
            .Do(call => _chunks[call.Arg<DocumentMetadata>().DocumentId.Value] = [.. call.Arg<IReadOnlyList<TextChunk>>()]);
        manager.GetChunksAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => _chunks[call.Arg<string>()]);

        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_embedder);
        services.AddSingleton<IVectorStore>(_store);
        services.AddSingleton<IEmbeddingVersionStore>(_versions);
        services.AddSingleton(_options);
        services.AddSingleton(manager);
        configure?.Invoke(services);
        services.AddRagNet(b =>
        {
            if (cached)
                b.UseCaching();
        });
        return services.BuildServiceProvider();
    }

    private static async Task IngestAsync(ServiceProvider sp, string documentId)
    {
        using var text = new MemoryStream(Encoding.UTF8.GetBytes($"The {Question} of {documentId}."));
        var result = await sp.GetRequiredService<IRagPipeline>().IngestAsync(
            text,
            new DocumentMetadata { DocumentId = new DocumentId(documentId), FileName = "a.txt", ContentType = "text/plain" },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess, result.IsSuccess ? null : result.Error.ToString());
    }

    private static async Task<IReadOnlyList<string>> SearchAsync(ServiceProvider sp, RetrievalOptions options)
    {
        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync(
            Question, options, TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess, result.IsSuccess ? null : result.Error.ToString());
        return [.. result.Value.Select(r => r.Chunk.DocumentId.Value).Order(StringComparer.Ordinal)];
    }

    private static Dictionary<string, MetadataValue> Filter(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private static EmbeddedChunk Unstamped(string documentId) => new()
    {
        Chunk = new TextChunk { Text = Question, DocumentId = new DocumentId(documentId), ChunkIndex = 0 },
        Embedding = new float[] { 1f, 0f },
    };

    /// <summary>Gives every text the same vector, whatever the model, so only the stamp tells two models apart.</summary>
    private sealed class NamedEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        public string? ModelId { get; set; }

        public int Calls { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(EmbeddingGeneratorMetadata) && ModelId is not null
                ? new EmbeddingGeneratorMetadata(defaultModelId: ModelId)
                : null;

        public void Dispose()
        {
        }
    }

    private sealed class MemoryVersions : IEmbeddingVersionStore
    {
        private readonly Dictionary<string, EmbeddingVersionStamp> _rows = new(StringComparer.Ordinal);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetAsync(string documentId, string modelId, int dimension, CancellationToken cancellationToken = default)
        {
            _rows[documentId] = new EmbeddingVersionStamp
            {
                DocumentId = documentId, ModelId = modelId, Dimension = dimension, EmbeddedAt = DateTimeOffset.UnixEpoch,
            };
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<EmbeddingVersionStamp>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<EmbeddingVersionStamp>>([.. _rows.Values]);

        public Task RemoveAsync(string documentId, CancellationToken cancellationToken = default)
        {
            _rows.Remove(documentId);
            return Task.CompletedTask;
        }
    }

    private sealed class NativeHybridStore : IVectorStore, IHybridSearchable
    {
        public IDictionary<string, MetadataValue>? Filter { get; private set; }

        public string? NativeOnlyCapability => null;

        public Task<IReadOnlyList<SearchResult>> HybridSearchAsync(
            string textQuery, ReadOnlyMemory<float> queryEmbedding, SearchOptions options,
            CancellationToken cancellationToken = default)
        {
            Filter = options.MetadataFilter;
            return Task.FromResult<IReadOnlyList<SearchResult>>(
                [new SearchResult { Chunk = Unstamped("new").Chunk, Score = 1 }]);
        }

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The native query must serve this request.");

        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
