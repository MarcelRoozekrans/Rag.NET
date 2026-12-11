using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.QueryTechniques;
using Rag.NET.Resilience;
using Rag.NET.Telemetry;
using Xunit;

namespace Rag.NET.Tests.Pipeline;

/// <summary>
/// End to end: per-operation call budgets cap a query's and a document's chat calls, and a spent
/// budget degrades the operation instead of failing it (#1106).
/// </summary>
public sealed class CallBudgetPipelineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Answers every chat call and counts them.</summary>
    private sealed class CountingChatClient(string reply) : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, reply);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "!");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        /// <summary>Nothing to release.</summary>
        public void Dispose()
        {
        }
    }

    private sealed class ConstantEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var embeddings = new GeneratedEmbeddings<Embedding<float>>();
            foreach (var _ in values) embeddings.Add(new Embedding<float>(new[] { 1f, 0f }));
            return Task.FromResult(embeddings);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        /// <summary>Nothing to release.</summary>
        public void Dispose()
        {
        }
    }

    private static IVectorStore SearchableStore()
    {
        var store = Substitute.For<IVectorStore>();
        store.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ => new List<SearchResult>
            {
                new() { Chunk = new TextChunk { Text = "context", DocumentId = new DocumentId("d"), ChunkIndex = 0 }, Score = 0.9 },
            });
        return store;
    }

    private static ServiceProvider BuildQueryPipeline(CountingChatClient chat, Action<IRagBuilder>? budgets)
    {
        var services = new ServiceCollection();
        services.AddSingleton(SearchableStore());
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ConstantEmbedder());
        services.AddSingleton<IChatClient>(chat);
        services.AddRagNet(rag =>
        {
            rag.UseHyde(o => o.HypothesisCount = 3);
            rag.UseMultiQueryRetrieval(o => o.VariantCount = 3);
            budgets?.Invoke(rag);
        });
        return services.BuildServiceProvider();
    }

    private static readonly RetrievalOptions HydeAndMultiQuery = new()
    {
        UseHyde = true,
        UseMultiQuery = true,
        UseReranking = false,
        UseSelfQuery = false,
    };

    [Fact]
    public async Task Unbudgeted_HydeUnderMultiQuery_MakesManyCalls()
    {
        // The baseline the cap exists for: without a budget one search fans out.
        var chat = new CountingChatClient("variant one\nvariant two\nvariant three");
        await using var sp = BuildQueryPipeline(chat, budgets: null);

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync("q", HydeAndMultiQuery, Ct);

        Assert.True(result.IsSuccess);
        Assert.True(chat.Calls > 1, $"expected a fan-out, saw {chat.Calls} calls");
    }

    [Fact]
    public async Task MaxCallsPerQueryOne_WithHydeAndMultiQuery_MakesOneCall_AndStillReturnsResults()
    {
        var chat = new CountingChatClient("variant one\nvariant two\nvariant three");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => b.MaxCallsPerQuery = 1));

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync("q", HydeAndMultiQuery, Ct);

        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.Error.ToString());
        Assert.NotEmpty(result.Value);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task IRetriever_CalledDirectly_OpensItsOwnQueryScope()
    {
        var chat = new CountingChatClient("variant one\nvariant two");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => { b.MaxCallsPerQuery = 1; b.Strict = true; }));

        var result = await sp.GetRequiredService<IRetriever>().RetrieveAsync("q", HydeAndMultiQuery, Ct);

        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.Error.ToString());
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task PerCallOverride_ReplacesTheRegisteredCap()
    {
        var chat = new CountingChatClient("variant one\nvariant two");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => b.MaxCallsPerQuery = 10));

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync(
            "q", HydeAndMultiQuery with { MaxLlmCalls = 0 }, Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, chat.Calls);
    }

    public static TheoryData<string> DecoratedRetrievers => ["deep-research", "time-weighting", "tag-retrieval"];

    [Theory]
    [MemberData(nameof(DecoratedRetrievers))]
    public async Task PerCallOverride_ThroughADecoratedRetriever_IsHonoured(string decorator)
    {
        var chat = new CountingChatClient("variant one\nvariant two");
        await using var sp = BuildQueryPipeline(chat, rag =>
        {
            switch (decorator)
            {
                case "deep-research": ((RagBuilder)rag).UseDeepResearch(new DeepResearchOptions { MaxDepth = 1 }); break;
                case "time-weighting": ((RagBuilder)rag).UseTimeWeighting(new TimeWeightedOptions()); break;
                default: ((RagBuilder)rag).UseTagRetrieval(new TagRetrievalOptions()); break;
            }

            rag.UseCallBudgets(b => b.MaxCallsPerQuery = 10);
        });

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync(
            "q", HydeAndMultiQuery with { MaxLlmCalls = 0 }, Ct);

        Assert.True(result.IsSuccess, result.IsSuccess ? "" : result.Error.ToString());
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task PerCallOverride_WithoutUseCallBudgets_FailsValidation()
    {
        var chat = new CountingChatClient("x");
        await using var sp = BuildQueryPipeline(chat, budgets: null);

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync(
            "q", HydeAndMultiQuery with { MaxLlmCalls = 1 }, Ct);

        var error = Assert.IsType<RagError.ValidationFailed>(result.Error);
        Assert.Contains(error.Failures, f => f.ErrorMessage.Contains("UseCallBudgets", StringComparison.Ordinal));
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task PerCallOverride_Negative_FailsValidation()
    {
        var chat = new CountingChatClient("x");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => b.MaxCallsPerQuery = 1));

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync(
            "q", HydeAndMultiQuery with { MaxLlmTokens = -1 }, Ct);

        Assert.IsType<RagError.ValidationFailed>(result.Error);
    }

    [Fact]
    public async Task AskAsync_AnswerCall_DoesNotCountAgainstTheQueryBudget()
    {
        var chat = new CountingChatClient("the answer");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => b.MaxCallsPerQuery = 0));

        var response = await sp.GetRequiredService<IRagPipeline>().AskAsync(
            "q", new RagOptions { Retrieval = HydeAndMultiQuery }, Ct);

        Assert.Equal("the answer", response.Answer);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task AskStreamingAsync_UnderStrict_StreamsTheAnswer()
    {
        var chat = new CountingChatClient("the answer");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => { b.MaxCallsPerQuery = 0; b.Strict = true; }));

        var text = new System.Text.StringBuilder();
        await foreach (var update in sp.GetRequiredService<IRagPipeline>().AskStreamingAsync(
            "q", new RagOptions { Retrieval = HydeAndMultiQuery }, Ct))
        {
            text.Append(update.TextDelta);
        }

        Assert.Contains("the answer", text.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task AnswerEngine_StreamedDirectlyUnderStrict_KeepsItsScopeAcrossYields()
    {
        var chat = new CountingChatClient("the answer");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => b.Strict = true));
        var engine = new Rag.NET.AnswerGeneration.ChatAnswerEngine(sp.GetRequiredService<IChatClient>());
        var sources = new List<SearchResult>
        {
            new() { Chunk = new TextChunk { Text = "context", DocumentId = new DocumentId("d"), ChunkIndex = 0 }, Score = 0.9 },
        };

        var text = new System.Text.StringBuilder();
        await foreach (var update in engine.AskStreamingAsync("q", sources, cancellationToken: Ct))
            text.Append(update.TextDelta);

        Assert.Contains("the answer", text.ToString(), StringComparison.Ordinal);
        Assert.Null(LlmCallScope.Current);
    }

    [Fact]
    public async Task Strict_RefusesACallOutsideAnyScope()
    {
        var chat = new CountingChatClient("x");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => b.Strict = true));

        await Assert.ThrowsAsync<UnbudgetedCallException>(
            () => sp.GetRequiredService<IChatClient>().GetResponseAsync("hi", cancellationToken: Ct));
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task MoneyBudget_StillFailsTheQuery()
    {
        var chat = new CountingChatClient("variant one");
        await using var sp = BuildQueryPipeline(chat, rag =>
        {
            rag.Services.AddSingleton<ICostLedger>(new InMemoryCostLedger());
            rag.UseCostBudgeting(o => o.DailyLimit = 0m);
            rag.UseCallBudgets(b => b.MaxCallsPerQuery = 5);
        });

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync("q", HydeAndMultiQuery, Ct);

        var error = Assert.IsType<RagError.CallRefused>(result.Error);
        Assert.IsType<BudgetExceededException>(error.Inner);
    }

    [Fact]
    public async Task QuerySpan_CarriesCallsSpentAndTheLimit()
    {
        var tags = new List<KeyValuePair<string, object?>>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, RagTelemetry.ActivitySource.Name, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (string.Equals(activity.OperationName, "ragnet.query", StringComparison.Ordinal))
                {
                    lock (tags) tags.AddRange(activity.TagObjects);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var chat = new CountingChatClient("variant one\nvariant two");
        await using var sp = BuildQueryPipeline(chat, rag => rag.UseCallBudgets(b => b.MaxCallsPerQuery = 1));

        var result = await sp.GetRequiredService<IRagPipeline>().RetrieveAsync("q", HydeAndMultiQuery, Ct);
        Assert.True(result.IsSuccess);

        lock (tags)
        {
            Assert.Contains(tags, t => string.Equals(t.Key, "llm.calls", StringComparison.Ordinal) && Equals(t.Value, 1));
            Assert.Contains(tags, t => string.Equals(t.Key, "llm.calls.limit", StringComparison.Ordinal) && Equals(t.Value, 1));
            Assert.Contains(tags, t => string.Equals(t.Key, "llm.tokens", StringComparison.Ordinal));
        }
    }

    // ── Ingestion ────────────────────────────────────────────────────────────

    private static ServiceProvider BuildIngestPipeline(CountingChatClient chat, Action<IRagBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IVectorStore>());
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new ConstantEmbedder());
        services.AddSingleton<IChatClient>(chat);
        services.AddSingleton(new ChunkingOptions { MaxChunkSize = 40, Overlap = 0 });
        services.AddRagNet(rag =>
        {
            rag.UseLlmMetadataExtraction();
            configure(rag);
        });
        return services.BuildServiceProvider();
    }

    private static Task<ZeroAlloc.Results.Result<IngestionResult, RagError>> IngestAsync(
        IServiceProvider sp, string id, IngestionOptions? options = null)
    {
        var text = string.Join(" ", Enumerable.Range(0, 40).Select(i => $"Sentence number {i} talks about topic {i}."));
        var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        return sp.GetRequiredService<IIngestor>().IngestAsync(
            stream,
            new DocumentMetadata { DocumentId = new DocumentId(id), FileName = id + ".txt", ContentType = "text/plain" },
            options,
            cancellationToken: Ct);
    }

    [Fact]
    public async Task MaxCallsPerDocument_StopsSpendingAtTheCap_AndTheNextDocumentStartsFresh()
    {
        var chat = new CountingChatClient("""{"topic":"x"}""");
        await using var sp = BuildIngestPipeline(chat, rag => rag.UseCallBudgets(b => b.MaxCallsPerDocument = 2));

        var first = await IngestAsync(sp, "a");
        Assert.True(first.IsSuccess, first.IsSuccess ? "" : first.Error.ToString());
        Assert.True(first.Value.ChunksStored > 2, "the document should have more chunks than the cap");
        Assert.Equal(2, chat.Calls);

        var second = await IngestAsync(sp, "b");
        Assert.True(second.IsSuccess);
        Assert.Equal(4, chat.Calls);
    }

    [Fact]
    public async Task IngestionOptionsOverride_ReplacesTheDocumentCap()
    {
        var chat = new CountingChatClient("""{"topic":"x"}""");
        await using var sp = BuildIngestPipeline(chat, rag => rag.UseCallBudgets(b => b.MaxCallsPerDocument = 2));

        var result = await IngestAsync(sp, "a", new IngestionOptions { MaxLlmCalls = 1 });

        Assert.True(result.IsSuccess);
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task IngestionOptionsOverride_WithoutUseCallBudgets_FailsValidation()
    {
        var chat = new CountingChatClient("""{"topic":"x"}""");
        await using var sp = BuildIngestPipeline(chat, _ => { });

        var result = await IngestAsync(sp, "a", new IngestionOptions { MaxLlmTokens = 10 });

        var error = Assert.IsType<RagError.ValidationFailed>(result.Error);
        Assert.Contains(error.Failures, f => f.ErrorMessage.Contains("UseCallBudgets", StringComparison.Ordinal));
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task IngestInsideAQueryScope_DoesNotShareTheQueryBudget()
    {
        var chat = new CountingChatClient("""{"topic":"x"}""");
        await using var sp = BuildIngestPipeline(chat, rag => rag.UseCallBudgets(b => { b.MaxCallsPerQuery = 0; b.MaxCallsPerDocument = 1; }));

        using (LlmCallScope.BeginQuery())
        {
            var result = await IngestAsync(sp, "a");
            Assert.True(result.IsSuccess);
            Assert.Equal(0, LlmCallScope.Current!.CallsSpent);
        }

        Assert.Equal(1, chat.Calls);
    }
}
