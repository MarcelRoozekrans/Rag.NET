using Microsoft.Extensions.AI;
using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Retrieval;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.GraphRag.Tests;

/// <summary>
/// #1111: global search sends a community report to the model only if the caller's retrieval
/// guards pass every document chunk the report was written from.
/// </summary>
/// <remarks>
/// Community 1 holds ALPHA, from a public chunk, and BRAVO, from a chunk the guard denies.
/// Community 2 holds CHARLIE, from a public chunk. The map phase must see only community 2's report.
/// </remarks>
public sealed class GraphGlobalSearchGuardTests : IAsyncDisposable
{
    private const string ReportOne = "Report one: alpha and bravo";
    private const string ReportTwo = "Report two: charlie";

    private readonly SqliteGraphStore _graph = new(":memory:");
    private readonly InMemoryVectorStore _documents = new();
    private readonly InMemoryVectorStore _chunkVectors = new();
    private readonly GraphChunkStore _chunks;
    private readonly RecordingChatClient _model = new();
    private readonly FixedEmbedder _embedder = new();

    public GraphGlobalSearchGuardTests() => _chunks = new GraphChunkStore(_chunkVectors);

    private static bool IsSecret(TextChunk chunk) => chunk.Text.Contains("secret", StringComparison.Ordinal);

    [Fact]
    public async Task AReportWithADeniedSourceNeverReachesTheMapPrompt()
    {
        await SeedAsync();
        var sut = Create([new DroppingGuard(IsSecret)]);

        await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.DoesNotContain(_model.Prompts, p => p.Contains(ReportOne, StringComparison.Ordinal));
        Assert.Contains(_model.Prompts, p => p.Contains(ReportTwo, StringComparison.Ordinal));
    }

    /// <remarks>
    /// Reports can also arrive in the candidate set, from a caller retrieving over the graph chunk
    /// store. A denied one must leave the results as well as stay out of the map prompt.
    /// </remarks>
    [Fact]
    public async Task ADeniedReportInTheCandidateSetIsNeitherMappedNorReturned()
    {
        await SeedAsync();
        var sut = Create([new DroppingGuard(IsSecret)]);
        var candidates = new List<SearchResult> { Report(1, ReportOne), Report(2, ReportTwo) };

        var results = await sut.HandleAsync(
            Context(), TestContext.Current.CancellationToken, (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(candidates));

        Assert.DoesNotContain(_model.Prompts, p => p.Contains(ReportOne, StringComparison.Ordinal));
        Assert.DoesNotContain(results, r => r.Chunk.Text.Contains(ReportOne, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenEveryReportIsDeniedTheModelIsNotCalled()
    {
        await SeedAsync();
        var sut = Create([new DroppingGuard(_ => true)]);

        var results = await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.Empty(_model.Prompts);
        Assert.Empty(results);
    }

    [Fact]
    public async Task AGuardsRedactionReachesTheMapPrompt()
    {
        await SeedAsync();
        var sut = Create([new RedactingGuard("charlie")]);

        await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.Contains(_model.Prompts, p => p.Contains("Report two: [REDACTED]", StringComparison.Ordinal));
        Assert.DoesNotContain(_model.Prompts, p => p.Contains("charlie", StringComparison.Ordinal));
    }

    /// <remarks>
    /// Detection renumbers communities on every run, and report chunks from earlier runs stay in
    /// the chunk store (#1112). A chunk whose text is not its community's current report describes
    /// members nobody can check any more, so it is dropped.
    /// </remarks>
    [Fact]
    public async Task AReportThatNoLongerMatchesItsCommunityIsDropped()
    {
        await SeedAsync();
        await StoreReportChunkAsync(2, "An old report about bravo", -3);
        var sut = Create([new DroppingGuard(_ => false)]);

        await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.DoesNotContain(_model.Prompts, p => p.Contains("An old report", StringComparison.Ordinal));
        Assert.Contains(_model.Prompts, p => p.Contains(ReportTwo, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithAGuardAndNoKeyedReadNoReportReachesTheModel()
    {
        await SeedAsync();
        var sut = new GraphGlobalSearchBehavior(
            _model, new GraphRagGlobalSearchOptions(), _chunks, _embedder,
            _graph, new NoLookupStore(), [new DroppingGuard(_ => false)]);

        await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.Empty(_model.Prompts);
    }

    [Fact]
    public async Task AnEmptyGuardListMapsEveryReport()
    {
        await SeedAsync();
        var sut = Create([]);

        await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.Contains(_model.Prompts, p => p.Contains(ReportOne, StringComparison.Ordinal));
        Assert.Contains(_model.Prompts, p => p.Contains(ReportTwo, StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        await _graph.DisposeAsync();
        _documents.Dispose();
        _chunkVectors.Dispose();
    }

    private static ValueTask<IReadOnlyList<SearchResult>> NoResults(RetrievalContext ctx, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<SearchResult>>([]);

    private static RetrievalContext Context() => new()
    {
        Query = "What are the main themes?",
        Options = new RetrievalOptions(),
    };

    private GraphGlobalSearchBehavior Create(IReadOnlyList<IRetrievalGuard> guards) =>
        new(_model, new GraphRagGlobalSearchOptions(), _chunks, _embedder, _graph, _documents, guards);

    private async Task SeedAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        await _graph.AddEntitiesAsync(
        [
            new GraphEntity("ALPHA", "Thing", "alpha") { SourceChunkIds = ["public_0"] },
            new GraphEntity("BRAVO", "Thing", "bravo") { SourceChunkIds = ["restricted_0"] },
            new GraphEntity("CHARLIE", "Thing", "charlie") { SourceChunkIds = ["public_1"] },
        ], ct);
        await _graph.SetCommunitiesAsync(
        [
            new Community(1, 0, ["ALPHA", "BRAVO"], ReportOne),
            new Community(2, 0, ["CHARLIE"], ReportTwo),
        ], ct);

        await _documents.StoreAsync(
        [
            Article("public", 0, "alpha is public"),
            Article("restricted", 0, "bravo is secret"),
            Article("public", 1, "charlie is public"),
        ], ct);

        await StoreReportChunkAsync(1, ReportOne, -1);
        await StoreReportChunkAsync(2, ReportTwo, -2);
    }

    private Task StoreReportChunkAsync(int communityId, string text, int index) =>
        _chunks.Store.StoreAsync(
            [new EmbeddedChunk { Chunk = Report(communityId, text, index).Chunk, Embedding = FixedEmbedder.Vector }],
            TestContext.Current.CancellationToken);

    private static SearchResult Report(int communityId, string text, int index = -1) => new()
    {
        Chunk = new TextChunk
        {
            Text = text,
            DocumentId = new DocumentId("ingested-doc"),
            ChunkIndex = index * 10 - communityId,
            Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal)
            {
                ["graph_type"] = "community_report",
                ["community_id"] = communityId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["community_level"] = "0",
            },
        },
        Score = 0.9,
    };

    private static EmbeddedChunk Article(string documentId, int index, string text) => new()
    {
        Chunk = new TextChunk { Text = text, DocumentId = new DocumentId(documentId), ChunkIndex = index },
        Embedding = FixedEmbedder.Vector,
    };

    /// <summary>Records every prompt and answers each with the same text.</summary>
    private sealed class RecordingChatClient : IChatClient
    {
        private readonly Lock _gate = new();

        public List<string> Prompts { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                foreach (var message in messages)
                {
                    Prompts.Add(message.Text);
                }
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "partial")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>Gives every text the same vector, so every stored chunk matches every query.</summary>
    private sealed class FixedEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        public static readonly float[] Vector = [0.1f, 0.2f, 0.3f];

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(Vector))));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>A document store with no keyed read.</summary>
    private sealed class NoLookupStore : IVectorStore
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResult>>([]);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
