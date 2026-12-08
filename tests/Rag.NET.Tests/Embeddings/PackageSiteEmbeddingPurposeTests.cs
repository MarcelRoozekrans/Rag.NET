using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Chunking;
using Rag.NET.Chunking.Semantic;
using Rag.NET.DependencyInjection;
using Rag.NET.Memory;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.QueryTechniques;
using Rag.NET.QueryTechniques.ContextualCompression;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Embeddings;

/// <summary>
/// The Memory, QueryTechniques and Chunking embedding sites name their purpose (#888). Without a
/// hook every call passes no options; the existing constructors pass none.
/// </summary>
public class PackageSiteEmbeddingPurposeTests
{
    private static EmbeddingPurposeOptions? Hook(bool hooked) => hooked ? PurposeHooks.Options() : null;

    private static EmbeddingGenerationOptions? Expected(bool hooked, EmbeddingPurpose purpose) =>
        !hooked ? null : purpose == EmbeddingPurpose.Query ? PurposeHooks.Query : PurposeHooks.Document;

    private static IServiceCollection BaseServices(PurposeRecordingEmbeddingGenerator embedder)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embedder);
        services.AddSingleton<IVectorStore>(new InMemoryVectorStore());
        services.AddSingleton(Substitute.For<IChatClient>());
        return services;
    }

    // ── Persistent conversation memory ───────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistentMemory_StoresTheExchangeAsDocument(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new PersistentConversationMemory(
            Substitute.For<IConversationMemory>(), new InMemoryVectorStore(), embedder, Hook(hooked),
            new PersistentMemoryOptions(), logger: null);

        await sut.StoreAsync("hello", "hi there", new SessionId("s1"), TestContext.Current.CancellationToken);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["User: hello\nAssistant: hi there"], call.Inputs);
        Assert.Same(Expected(hooked, EmbeddingPurpose.Document), call.Options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersistentMemory_RecallsWithTheQueryAsQuery(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var inner = Substitute.For<IConversationMemory>();
        inner.ProcessAsync(Arg.Any<IReadOnlyList<ChatMessage>>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(ci.Arg<IReadOnlyList<ChatMessage>>()));
        var sut = new PersistentConversationMemory(
            inner, new InMemoryVectorStore(), embedder, Hook(hooked), new PersistentMemoryOptions(), logger: null);

        await sut.ProcessAsync([new ChatMessage(ChatRole.User, "what did I say?")], TestContext.Current.CancellationToken);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["what did I say?"], call.Inputs);
        Assert.Same(Expected(hooked, EmbeddingPurpose.Query), call.Options);
    }

    [Fact]
    public async Task UsePersistentMemory_PassesTheRegisteredHook()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sp = BaseServices(embedder)
            .AddRagNet(rag => rag
                .UseConversationMemory(configure: mem => mem.UsePersistentMemory())
                .UseEmbeddingPurpose("test", PurposeHooks.Options().Hook))
            .BuildServiceProvider();

        var memory = Assert.IsType<PersistentConversationMemory>(sp.GetRequiredService<IConversationMemory>());
        await memory.StoreAsync("a", "b", new SessionId("s1"), TestContext.Current.CancellationToken);

        Assert.Same(PurposeHooks.Document, Assert.Single(embedder.Calls).Options);
    }

    // ── Extractive compression ───────────────────────────────────────────────

    private static SearchResult[] Sources() =>
    [
        new()
        {
            Chunk = new TextChunk { Text = "First fact here. Second fact here. Third fact here.", DocumentId = new DocumentId("d"), ChunkIndex = 0 },
            Score = 0.9,
        },
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtractiveCompressor_EmbedsTheQueryAsQueryAndTheSentencesAsDocument(bool hooked)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new ExtractiveCompressor(embedder, Hook(hooked), new ContextualCompressionOptions(), logger: null);

        await sut.CompressAsync(Sources(), "the query", TestContext.Current.CancellationToken);

        Assert.Collection(
            embedder.Calls,
            query =>
            {
                Assert.Equal(["the query"], query.Inputs);
                Assert.Same(Expected(hooked, EmbeddingPurpose.Query), query.Options);
            },
            sentences =>
            {
                Assert.Equal(3, sentences.Inputs.Count);
                Assert.Same(Expected(hooked, EmbeddingPurpose.Document), sentences.Options);
            });
    }

    [Fact]
    public async Task UseContextualCompression_PassesTheRegisteredHook()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sp = BaseServices(embedder)
            .AddRagNet(rag => rag
                .UseContextualCompression()
                .UseEmbeddingPurpose("test", PurposeHooks.Options().Hook))
            .BuildServiceProvider();

        await sp.GetRequiredService<IContextualCompressor>()
            .CompressAsync(Sources(), "the query", TestContext.Current.CancellationToken);

        Assert.Equal([PurposeHooks.Query, PurposeHooks.Document], embedder.Calls.Select(c => c.Options));
    }

    // ── Semantic chunking ────────────────────────────────────────────────────

    private static readonly SemanticChunkingOptions ChunkingOptions =
        new() { BreakpointPercentile = 0.5f, MinChunkSize = 1, MaxChunkSize = 5000 };

    private static DocumentSection Section() => new()
    {
        Text = "Topic A first. Topic A second. Topic B entirely different.",
        DocumentId = new DocumentId("doc-1"),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SemanticChunking_EmbedsSentencesAsDocument(bool hooked)
    {
        var ct = TestContext.Current.CancellationToken;
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new SemanticChunkingStrategy(embedder, Hook(hooked), ChunkingOptions);

        await sut.ChunkAsync(Section(), new ChunkingOptions(), ct).ToListAsync(ct);

        var call = Assert.Single(embedder.Calls);
        Assert.Equal(3, call.Inputs.Count);
        Assert.Same(Expected(hooked, EmbeddingPurpose.Document), call.Options);
    }

    [Fact]
    public async Task SemanticChunking_EmbedsSectionsAsDocument()
    {
        var ct = TestContext.Current.CancellationToken;
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new SemanticChunkingStrategy(embedder, PurposeHooks.Options(), ChunkingOptions);
        DocumentSection[] sections =
        [
            new() { Text = "One.", DocumentId = new DocumentId("doc-1") },
            new() { Text = "Two.", DocumentId = new DocumentId("doc-1") },
        ];

        await sut.ChunkDocumentAsync(sections.ToAsyncEnumerable(), new ChunkingOptions(), ct).ToListAsync(ct);

        Assert.Same(PurposeHooks.Document, Assert.Single(embedder.Calls).Options);
    }

    [Fact]
    public async Task SemanticChunking_ASeparateChunkingEmbedder_GetsNoOptions()
    {
        var ct = TestContext.Current.CancellationToken;
        var main = new PurposeRecordingEmbeddingGenerator();
        var chunking = new PurposeRecordingEmbeddingGenerator();
        var options = new SemanticChunkingOptions
        {
            BreakpointPercentile = 0.5f, MinChunkSize = 1, MaxChunkSize = 5000, ChunkingEmbedder = chunking,
        };
        var sut = new SemanticChunkingStrategy(main, PurposeHooks.Options(), options);

        await sut.ChunkAsync(Section(), new ChunkingOptions(), ct).ToListAsync(ct);

        Assert.Empty(main.Calls);
        Assert.Null(Assert.Single(chunking.Calls).Options);
    }

    [Fact]
    public async Task SemanticChunking_TheExistingConstructor_PassesNoOptions()
    {
        var ct = TestContext.Current.CancellationToken;
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sut = new SemanticChunkingStrategy(embedder, ChunkingOptions);

        await sut.ChunkAsync(Section(), new ChunkingOptions(), ct).ToListAsync(ct);

        Assert.Null(Assert.Single(embedder.Calls).Options);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UseSemanticChunking_ActivatesWithTwoConstructors_AndPassesTheRegisteredHook(bool refinementOnly)
    {
        var ct = TestContext.Current.CancellationToken;
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var sp = BaseServices(embedder)
            .AddRagNet(rag =>
            {
                if (refinementOnly)
                    rag.UseSemanticRefinement(ChunkingOptions);
                else
                    rag.UseSemanticChunking(ChunkingOptions);
                rag.UseEmbeddingPurpose("test", PurposeHooks.Options().Hook);
            })
            .BuildServiceProvider();

        var sut = sp.GetRequiredService<SemanticChunkingStrategy>();
        Assert.Same(sut, sp.GetRequiredService<IChunkRefinementStrategy>());
        await sut.ChunkAsync(Section(), new ChunkingOptions(), ct).ToListAsync(ct);

        Assert.Same(PurposeHooks.Document, Assert.Single(embedder.Calls).Options);
    }
}
