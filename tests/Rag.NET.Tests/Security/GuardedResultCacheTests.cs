using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Security;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Security;

/// <summary>
/// The result cache wraps the retrieval guards, so a list one caller may see must not answer the
/// same question from another caller.
/// </summary>
public class GuardedResultCacheTests
{
    private sealed class Caller(string role) : ICallerContext
    {
        public string Role { get; set; } = role;

        public IReadOnlyList<string> GetRoles() => [Role];
    }

    private static async Task<ServiceProvider> BuildAsync(ICallerContext caller, Action<IRagBuilder> guards)
    {
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call => new GeneratedEmbeddings<Embedding<float>>(
                call.Arg<IEnumerable<string>>().Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        var store = new InMemoryVectorStore();
        await store.StoreAsync(
            [
                new EmbeddedChunk
                {
                    Chunk = new TextChunk
                    {
                        Text = "salaries",
                        DocumentId = new DocumentId("d"),
                        ChunkIndex = 0,
                        Metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal) { ["allowed_roles"] = "hr" },
                    },
                    Embedding = new float[] { 1f, 0f },
                },
            ],
            TestContext.Current.CancellationToken);

        var services = new ServiceCollection();
        services.AddSingleton(embedder);
        services.AddSingleton<IVectorStore>(store);
        services.AddSingleton(caller);
        services.AddRagNet(b =>
        {
            guards(b);
            b.UseCaching();
        });
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("hr", "guest", 1, 0)]
    [InlineData("guest", "hr", 0, 1)]
    public async Task WithRbac_EachCallerGetsTheirOwnResults(string first, string second, int firstCount, int secondCount)
    {
        var ct = TestContext.Current.CancellationToken;
        var caller = new Caller(first);
        await using var sp = await BuildAsync(caller, b => b.UseRbac(_ => { }));
        var retriever = sp.GetRequiredService<IRetriever>();

        var firstResults = await retriever.RetrieveAsync("salaries", cancellationToken: ct);
        caller.Role = second;
        var secondResults = await retriever.RetrieveAsync("salaries", cancellationToken: ct);

        Assert.Equal(firstCount, firstResults.Value.Count);
        Assert.Equal(secondCount, secondResults.Value.Count);
    }

    /// <remarks>Nothing says what a host's own guard depends on, so it counts as caller-dependent.</remarks>
    [Fact]
    public async Task WithAnyGuard_ItRunsForEveryRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        var guard = Substitute.For<IRetrievalGuard>();
        guard.Inspect(Arg.Any<IReadOnlyList<SearchResult>>()).Returns(call => call.Arg<IReadOnlyList<SearchResult>>());
        await using var sp = await BuildAsync(new Caller("hr"), b => b.Services.AddSingleton(guard));
        var retriever = sp.GetRequiredService<IRetriever>();

        await retriever.RetrieveAsync("salaries", cancellationToken: ct);
        await retriever.RetrieveAsync("salaries", cancellationToken: ct);

        guard.Received(2).Inspect(Arg.Any<IReadOnlyList<SearchResult>>());
    }

    [Fact]
    public async Task WithoutGuards_TheResultCacheStillAnswers()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new RetrievalOptions { UseCacheEmbedding = false };
        await using var sp = await BuildAsync(new Caller("hr"), _ => { });
        var retriever = sp.GetRequiredService<IRetriever>();

        await retriever.RetrieveAsync("salaries", options, ct);
        await sp.GetRequiredService<IVectorStore>().DeleteByDocumentIdAsync("d", ct);

        Assert.Single((await retriever.RetrieveAsync("salaries", options, ct)).Value);
    }
}
