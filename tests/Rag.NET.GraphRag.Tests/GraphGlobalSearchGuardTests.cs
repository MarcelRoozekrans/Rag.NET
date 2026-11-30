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
    /// the chunk store (#1112). The text mapped is the community's current report, once per
    /// community, so a stale chunk's text never reaches the model and is never judged by members
    /// it was not written from.
    /// </remarks>
    [Fact]
    public async Task AStaleReportChunkMapsItsCommunitysCurrentReportOnce()
    {
        await SeedAsync();
        await StoreReportChunkAsync(2, "An old report about bravo", -3);
        var sut = Create([new DroppingGuard(_ => false)]);

        await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.DoesNotContain(_model.Prompts, p => p.Contains("An old report", StringComparison.Ordinal));
        var mapPrompt = Assert.Single(_model.Prompts, p => p.Contains(ReportTwo, StringComparison.Ordinal));
        Assert.Equal(1, CountOf(mapPrompt, ReportTwo));
    }

    /// <remarks>
    /// A guard further down the pipeline may already have redacted a report in the candidate set.
    /// It is still its community's report, so it is still mapped, with the text the guards here
    /// leave of the current report.
    /// </remarks>
    [Fact]
    public async Task AReportAlreadyRedactedDownstreamIsStillMapped()
    {
        await SeedAsync();
        var sut = Create([new RedactingGuard("charlie")]);
        var candidates = new List<SearchResult> { Report(2, "Report two: [REDACTED]") };

        await sut.HandleAsync(
            Context(), TestContext.Current.CancellationToken, (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(candidates));

        Assert.Contains(_model.Prompts, p => p.Contains("Report two: [REDACTED]", StringComparison.Ordinal));
    }

    /// <remarks>
    /// A report is written from the relationships between its members as well as from the members,
    /// so a relationship whose own source is denied hides the report even when every member passes.
    /// </remarks>
    [Fact]
    public async Task AReportWithADeniedInternalRelationshipNeverReachesTheMapPrompt()
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        await _graph.AddEntitiesAsync([new GraphEntity("DELTA", "Thing", "delta") { SourceChunkIds = ["public_2"] }], ct);
        await _graph.AddRelationshipsAsync(
            [new GraphRelationship("CHARLIE", "DELTA", "shares a secret with") { SourceChunkIds = ["restricted_0"] }], ct);
        await _graph.SetCommunitiesAsync(
        [
            new Community(1, 0, ["ALPHA", "BRAVO"], ReportOne),
            new Community(2, 0, ["CHARLIE", "DELTA"], ReportTwo),
        ], ct);
        await _documents.StoreAsync([Article("public", 2, "delta is public")], ct);
        var sut = Create([new DroppingGuard(IsSecret)]);

        await sut.HandleAsync(Context(), ct, NoResults);

        Assert.Empty(_model.Prompts);
    }

    /// <remarks>
    /// Text written from several sources is inspected under each source's metadata, so a guard that
    /// redacts by metadata applies the policy of every source, not only of the first.
    /// </remarks>
    [Fact]
    public async Task ARedactionRequiredByAnySourceReachesTheMapPrompt()
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        await _graph.AddEntitiesAsync(
            [new GraphEntity("CHARLIE", "Thing", "charlie") { SourceChunkIds = ["pii_0"] }], ct);
        await _documents.StoreAsync(
        [
            new EmbeddedChunk
            {
                Chunk = new TextChunk
                {
                    Text = "charlie again",
                    DocumentId = new DocumentId("pii"),
                    ChunkIndex = 0,
                    Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["tier"] = "pii" },
                },
                Embedding = FixedEmbedder.Vector,
            },
        ], ct);
        var sut = Create([new MetadataRedactingGuard("tier", "pii", "charlie")]);

        await sut.HandleAsync(Context(), ct, NoResults);

        Assert.Contains(_model.Prompts, p => p.Contains("Report two: [REDACTED]", StringComparison.Ordinal));
        Assert.DoesNotContain(_model.Prompts, p => p.Contains("charlie", StringComparison.Ordinal));
    }

    /// <remarks>
    /// A guard keyed on the report's own metadata saw the report chunk before #1111. The report is
    /// still presented as that chunk, so such a guard still applies.
    /// </remarks>
    [Fact]
    public async Task AGuardKeyedOnTheReportsOwnMetadataStillApplies()
    {
        await SeedAsync();
        var sut = Create([new MetadataRedactingGuard("graph_type", "community_report", "charlie")]);

        await sut.HandleAsync(Context(), TestContext.Current.CancellationToken, NoResults);

        Assert.Contains(_model.Prompts, p => p.Contains("Report two: [REDACTED]", StringComparison.Ordinal));
        Assert.DoesNotContain(_model.Prompts, p => p.Contains("charlie", StringComparison.Ordinal));
    }

    /// <remarks>
    /// Sources are told apart by typed metadata. The number 3 and the string "3" are different to
    /// a guard, so a source carrying one must not be skipped as a repeat of a source carrying the other.
    /// </remarks>
    [Fact]
    public async Task SourcesWhoseMetadataDiffersOnlyInTypeAreBothApplied()
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        await _graph.AddEntitiesAsync(
            [new GraphEntity("CHARLIE", "Thing", "charlie") { SourceChunkIds = ["number_0", "text_0"] }], ct);
        await _documents.StoreAsync(
        [
            Tagged("number", "charlie as a number", 3),
            Tagged("text", "charlie as text", "3"),
        ], ct);
        var sut = Create([new MetadataRedactingGuard("tier", "3", "charlie")]);

        await sut.HandleAsync(Context(), ct, NoResults);

        Assert.Contains(_model.Prompts, p => p.Contains("Report two: [REDACTED]", StringComparison.Ordinal));
    }

    /// <remarks>
    /// Each source is presented with its own document and index, so a guard keyed on the document
    /// applies even when two sources carry identical metadata.
    /// </remarks>
    [Fact]
    public async Task AGuardKeyedOnASourcesDocumentApplies()
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        await _graph.AddEntitiesAsync(
            [new GraphEntity("CHARLIE", "Thing", "charlie") { SourceChunkIds = ["special_0"] }], ct);
        await _documents.StoreAsync([Article("special", 0, "charlie again")], ct);
        var sut = Create([new MappingGuard(chunk => string.Equals(chunk.DocumentId.Value, "special", StringComparison.Ordinal)
            ? chunk.Text.Replace("charlie", "[REDACTED]", StringComparison.Ordinal)
            : chunk.Text)]);

        await sut.HandleAsync(Context(), ct, NoResults);

        Assert.Contains(_model.Prompts, p => p.Contains("Report two: [REDACTED]", StringComparison.Ordinal));
    }

    /// <remarks>
    /// Drops are decided on the original text under every source. One source's guard redacting a
    /// word must not hide that word from another source's guard that drops text containing it,
    /// whichever source comes first.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADropUnderAnySourceDoesNotDependOnSourceOrder(bool redactorFirst)
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        await _graph.AddEntitiesAsync(
        [
            new GraphEntity("CHARLIE", "Thing", "charlie")
            {
                SourceChunkIds = redactorFirst ? ["redactor_0", "dropper_0"] : ["dropper_0", "redactor_0"],
            },
        ], ct);
        await _documents.StoreAsync([Article("redactor", 0, "charlie a"), Article("dropper", 0, "charlie b")], ct);
        var sut = Create([new MappingGuard(chunk => chunk.DocumentId.Value switch
        {
            "redactor" => chunk.Text.Replace("charlie", "[REDACTED]", StringComparison.Ordinal),
            "dropper" when chunk.Text.Contains("Report", StringComparison.Ordinal)
                && chunk.Text.Contains("charlie", StringComparison.Ordinal) => null,
            _ => chunk.Text,
        })]);

        await sut.HandleAsync(Context(), ct, NoResults);

        Assert.DoesNotContain(_model.Prompts, p => p.Contains("Report two", StringComparison.Ordinal));
    }

    /// <remarks>
    /// A chunk that is the source of several members is inspected once, not once per member.
    /// </remarks>
    [Fact]
    public async Task ASourceSharedByMembersIsInspectedOnce()
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        await _graph.AddEntitiesAsync([new GraphEntity("DELTA", "Thing", "delta") { SourceChunkIds = ["public_1"] }], ct);
        await _graph.SetCommunitiesAsync([new Community(2, 0, ["CHARLIE", "DELTA"], ReportTwo)], ct);
        var inspected = 0;
        var sut = Create([new MappingGuard(chunk =>
        {
            if (chunk.Text.StartsWith("Report two", StringComparison.Ordinal)
                && string.Equals(chunk.DocumentId.Value, "public", StringComparison.Ordinal))
            {
                inspected++;
            }

            return chunk.Text;
        })]);

        await sut.HandleAsync(Context(), ct, NoResults);

        // Two passes, one to decide drops and one to chain redactions, each once for the shared chunk.
        Assert.Equal(2, inspected);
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

    /// <remarks>
    /// A handed-down report whose community is gone is left out. That must not stop global search
    /// when the graph chunk store holds current reports: it fetches them as it would for no report.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhenNoHandedDownReportSurvivesTheChunkStoreIsAsked(bool guarded)
    {
        await SeedAsync();
        var sut = Create(guarded ? [new DroppingGuard(IsSecret)] : []);
        var candidates = new List<SearchResult> { Report(9, "A legacy report about a deleted community") };

        await sut.HandleAsync(
            Context(), TestContext.Current.CancellationToken, (_, _) => ValueTask.FromResult<IReadOnlyList<SearchResult>>(candidates));

        Assert.DoesNotContain(_model.Prompts, p => p.Contains("legacy report", StringComparison.Ordinal));
        Assert.Contains(_model.Prompts, p => p.Contains(ReportTwo, StringComparison.Ordinal));
    }

    /// <remarks>
    /// The report text and the sources it is judged by are read at different moments. A removal
    /// landing between the two reads drops the report and the denied source together; the report
    /// read before it must not then pass on the sources that are left.
    /// </remarks>
    [Fact]
    public async Task AReportReadBeforeARemovalIsNotJudgedByTheSourcesLeftAfterIt()
    {
        await SeedAsync();
        var ct = TestContext.Current.CancellationToken;
        const string reportThree = "Report three: echo in both versions";
        await _graph.AddEntitiesAsync(
            [new GraphEntity("ECHO", "Thing", "echo") { SourceDocumentId = "public", SourceChunkIds = ["public_2"] }], ct);
        await _graph.AddEntitiesAsync(
            [new GraphEntity("ECHO", "Thing", "secret echo") { SourceDocumentId = "restricted", SourceChunkIds = ["restricted_1"] }], ct);
        var communities = (await _graph.GetFullGraphAsync(ct)).Communities.ToList();
        communities.Add(new Community(3, 0, ["ECHO"], reportThree));
        await _graph.SetCommunitiesAsync(communities, ct);
        await _documents.StoreAsync([Article("public", 2, "echo is public"), Article("restricted", 1, "echo is secret")], ct);
        await StoreReportChunkAsync(3, reportThree, -4);
        var racing = new RemovingGraphStore(_graph, "restricted");
        var sut = new GraphGlobalSearchBehavior(
            _model, new GraphRagGlobalSearchOptions(), _chunks, _embedder, racing, _documents, [new DroppingGuard(IsSecret)]);

        await sut.HandleAsync(Context(), ct, NoResults);

        Assert.True(racing.Removed);
        Assert.DoesNotContain(_model.Prompts, p => p.Contains(reportThree, StringComparison.Ordinal));
        Assert.Contains(_model.Prompts, p => p.Contains(ReportTwo, StringComparison.Ordinal));
    }

    /// <summary>Removes a document from the graph right after the first community read returns.</summary>
    /// <param name="inner">The real store.</param>
    /// <param name="documentId">The document to remove.</param>
    private sealed class RemovingGraphStore(SqliteGraphStore inner, string documentId) : IGraphStore
    {
        public bool Removed { get; private set; }

        public async Task<IReadOnlyList<Community>> GetCommunitiesAsync(
            IReadOnlyCollection<int> ids, CancellationToken ct = default)
        {
            var communities = await inner.GetCommunitiesAsync(ids, ct);
            if (!Removed)
            {
                Removed = true;
                _ = await inner.RemoveDocumentAsync(documentId, ct);
            }

            return communities;
        }

        public Task<IReadOnlyList<GraphEntity>> GetEntitiesAsync(
            IReadOnlyList<string> names, CancellationToken ct = default) =>
            inner.GetEntitiesAsync(names, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(
            IReadOnlyList<string> names, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(names, ct);

        public Task AddEntitiesAsync(IReadOnlyList<GraphEntity> entities, CancellationToken ct = default) =>
            inner.AddEntitiesAsync(entities, ct);

        public Task SetPageRankScoresAsync(IReadOnlyDictionary<string, double> scores, CancellationToken ct = default) =>
            inner.SetPageRankScoresAsync(scores, ct);

        public Task AddRelationshipsAsync(IReadOnlyList<GraphRelationship> relationships, CancellationToken ct = default) =>
            inner.AddRelationshipsAsync(relationships, ct);

        public Task<IReadOnlyList<GraphEntity>> GetNeighborsAsync(string entityName, int depth, CancellationToken ct = default) =>
            inner.GetNeighborsAsync(entityName, depth, ct);

        public Task<IReadOnlyList<GraphRelationship>> GetRelationshipsAsync(string entityName, CancellationToken ct = default) =>
            inner.GetRelationshipsAsync(entityName, ct);

        public Task SetCommunitiesAsync(IReadOnlyList<Community> communities, CancellationToken ct = default) =>
            inner.SetCommunitiesAsync(communities, ct);

        public Task<IReadOnlyList<Community>> GetCommunitiesForEntityAsync(string entityName, CancellationToken ct = default) =>
            inner.GetCommunitiesForEntityAsync(entityName, ct);

        public Task<GraphSnapshot> GetFullGraphAsync(CancellationToken ct = default) => inner.GetFullGraphAsync(ct);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken ct = default) =>
            inner.DeleteByDocumentIdAsync(documentId, ct);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _graph.DisposeAsync();
        _documents.Dispose();
        _chunkVectors.Dispose();
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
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

    private static EmbeddedChunk Tagged(string documentId, string text, MetadataValue tier) => new()
    {
        Chunk = new TextChunk
        {
            Text = text,
            DocumentId = new DocumentId(documentId),
            ChunkIndex = 0,
            Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["tier"] = tier },
        },
        Embedding = FixedEmbedder.Vector,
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
