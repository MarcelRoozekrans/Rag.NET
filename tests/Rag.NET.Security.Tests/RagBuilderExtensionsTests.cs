using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Security;
using Xunit;

namespace Rag.NET.Security.Tests;

public class RagBuilderExtensionsTests
{
    /// <summary>
    /// The minimum a user actually registers — vector store, embedding generator, chat client —
    /// with no logging at all. A missing logger must degrade to no logging, never to a crash.
    /// </summary>
    private static IServiceCollection ServicesWithoutLogging()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IChatClient>());
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton(Substitute.For<IVectorStore>());
        return services;
    }

    [Fact]
    public void UseChunkSanitiser_WithoutLoggingRegistered_Resolves()
    {
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag.UseChunkSanitiser()).BuildServiceProvider();
        Assert.IsType<RegexChunkSanitiser>(sp.GetRequiredService<IChunkSanitiser>());
    }

    [Fact]
    public void UseLlmChunkSanitiser_WithoutLoggingRegistered_Resolves()
    {
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag.UseLlmChunkSanitiser()).BuildServiceProvider();
        Assert.IsType<LlmChunkSanitiser>(sp.GetRequiredService<IChunkSanitiser>());
    }

    [Fact]
    public void UseQuerySanitiser_WithoutLoggingRegistered_Resolves()
    {
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag.UseQuerySanitiser()).BuildServiceProvider();
        Assert.IsType<RegexQuerySanitiser>(sp.GetRequiredService<IQuerySanitiser>());
    }

    [Fact]
    public void UseLlmQuerySanitiser_WithoutLoggingRegistered_Resolves()
    {
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag.UseLlmQuerySanitiser()).BuildServiceProvider();
        Assert.IsType<LlmQuerySanitiser>(sp.GetRequiredService<IQuerySanitiser>());
    }

    [Fact]
    public void UseRetrievalGuard_WithoutLoggingRegistered_Resolves()
    {
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag.UseRetrievalGuard()).BuildServiceProvider();
        Assert.IsType<RegexRetrievalGuard>(sp.GetRequiredService<IRetrievalGuard>());
    }

    [Fact]
    public void UseTrustLevelGuard_WithoutLoggingRegistered_Resolves()
    {
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag.UseTrustLevelGuard()).BuildServiceProvider();
        Assert.IsType<TrustLevelRetrievalGuard>(sp.GetRequiredService<IRetrievalGuard>());
    }

    [Fact]
    public void UseRbac_WithUntaggedDeny_ResolvesAGuardThatDeniesUntaggedChunks()
    {
        var services = ServicesWithoutLogging();
        services.AddSingleton(Substitute.For<ICallerContext>());
        var sp = services.AddRagNet(rag => rag.UseRbac(o => o.Untagged = UntaggedChunks.Deny)).BuildServiceProvider();

        var guard = sp.GetRequiredService<IRetrievalGuard>();

        Assert.Empty(guard.Inspect([UntaggedResult()]));
    }

    [Fact]
    public void UseRbac_WithoutOptions_ResolvesAGuardThatPassesUntaggedChunks()
    {
        var services = ServicesWithoutLogging();
        services.AddSingleton(Substitute.For<ICallerContext>());
        var sp = services.AddRagNet(rag => rag.UseRbac()).BuildServiceProvider();

        var guard = sp.GetRequiredService<IRetrievalGuard>();

        Assert.Single(guard.Inspect([UntaggedResult()]));
    }

    [Fact]
    public void UseTrustLevelGuard_Twice_EachGuardKeepsItsOwnOptions()
    {
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag
                .UseTrustLevelGuard(o => o.Untagged = UntaggedChunks.Deny)
                .UseTrustLevelGuard())
            .BuildServiceProvider();

        var guards = sp.GetServices<IRetrievalGuard>().ToList();

        Assert.Equal(2, guards.Count);
        Assert.Empty(guards[0].Inspect([UntaggedResult()]));
        Assert.Single(guards[1].Inspect([UntaggedResult()]));
    }

    private static SearchResult UntaggedResult() => new()
    {
        Score = 1.0,
        Chunk = new TextChunk { Text = "text", DocumentId = new DocumentId("doc"), ChunkIndex = 0 },
    };

    [Fact]
    public void AddAuditWiring_WithoutAddRagNetFirst_ThrowsInvalidOperationException()
    {
        var services = new ServiceCollection();
        // Create a RagBuilder manually without calling AddRagNet (so no RetrievalPipelineBuilder registered)
        var builder = new RagBuilder(services);

        var ex = Assert.Throws<InvalidOperationException>(() => builder.AddAuditWiring(new AuditLogOptions()));
        Assert.Contains("AddRagNet", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Issue #195: the audit wiring and every answer-engine <c>Use*</c> both registered
    /// <c>IAnswerEngine</c>, so whichever ran last won and calling them in this order dropped the
    /// audit decorator. Retrieval auditing kept working, which makes it a <i>partial</i> silent
    /// failure — an audit log that reads as complete and records no answers at all.
    /// </summary>
    [Fact]
    public async Task AddAuditWiring_ThenAnAnswerEngineRegistration_StillAuditsTheAnswer()
    {
        var auditLog = Substitute.For<IAuditLog>();
        var engine = Substitute.For<IAnswerEngine>();
        engine.AskAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<SearchResult>>(), Arg.Any<RagOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new RagResponse { Answer = "from the engine", Sources = [] });

        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new float[] { 0.1f })]));
        var vectorStore = Substitute.For<IVectorStore>();
        vectorStore.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(new List<SearchResult>());

        var services = new ServiceCollection();
        services.AddSingleton(embedder);
        services.AddSingleton(vectorStore);
        services.AddRagNet(rag =>
        {
            rag.AddAuditWiring(new AuditLogOptions());

            // What UseMapReduceAnswerEngine, UseRefineAnswerEngine, UseFlare and the rest all do.
            rag.Services.AddSingleton(engine);

            rag.Services.AddSingleton(auditLog);
        });

        var sp = services.BuildServiceProvider();
        var response = await sp.GetRequiredService<IRagPipeline>()
            .AskAsync("query", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("from the engine", response.Answer);
        await auditLog.Received(1).LogAnswerAsync(Arg.Any<AuditAnswerEvent>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The compliance record must have one entry per retrieval, not one per audit-wiring call.
    /// <c>AddFirst</c> used to insert unconditionally, so a layered composition root that reached
    /// this method twice put <c>AuditRetrievalBehavior</c> into the pipeline twice and every query
    /// was audited twice — a duplicated audit trail, with nothing about the container looking wrong.
    /// </summary>
    [Fact]
    public async Task AddAuditWiring_CalledTwice_AuditsEachRetrievalOnce()
    {
        var auditLog = Substitute.For<IAuditLog>();
        var vectorStore = Substitute.For<IVectorStore>();
        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new float[] { 0.1f })]));
        vectorStore.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(new List<SearchResult>());

        var services = new ServiceCollection();
        services.AddSingleton(vectorStore);
        services.AddSingleton(embedder);
        // The audit wiring also wraps the answer engine, whose ChatAnswerEngine fallback needs one.
        services.AddSingleton(Substitute.For<IChatClient>());
        services.AddRagNet(rag =>
        {
            rag.AddAuditWiring(new AuditLogOptions());
            rag.AddAuditWiring(new AuditLogOptions());

            // Registered last so it wins over the SqliteAuditLog the extension registers — the
            // behaviour resolves IAuditLog, so this is what it will write through.
            rag.Services.AddSingleton(auditLog);
        });

        var sp = services.BuildServiceProvider();
        _ = await sp.GetRequiredService<IRagPipeline>()
            .RetrieveAsync("query", cancellationToken: TestContext.Current.CancellationToken);

        await auditLog.Received(1).LogRetrievalAsync(Arg.Any<AuditRetrievalEvent>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The answer half of the same rule. Last-wins on <c>IAnswerEngine</c> used to collapse a
    /// repeated call by itself; a decoration list does not, so the collapsing is now the seam's
    /// first-wins key rather than a side effect of how the registration happened to work.
    /// </summary>
    [Fact]
    public async Task AddAuditWiring_CalledTwice_AuditsEachAnswerOnce()
    {
        var auditLog = Substitute.For<IAuditLog>();
        var engine = Substitute.For<IAnswerEngine>();
        engine.AskAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<SearchResult>>(), Arg.Any<RagOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new RagResponse { Answer = "from the engine", Sources = [] });

        var embedder = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embedder.GenerateAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<EmbeddingGenerationOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new float[] { 0.1f })]));
        var vectorStore = Substitute.For<IVectorStore>();
        vectorStore.SearchAsync(Arg.Any<ReadOnlyMemory<float>>(), Arg.Any<SearchOptions>(), Arg.Any<CancellationToken>())
            .Returns(new List<SearchResult>());

        var services = new ServiceCollection();
        services.AddSingleton(embedder);
        services.AddSingleton(vectorStore);
        services.AddSingleton(engine);
        services.AddRagNet(rag =>
        {
            rag.AddAuditWiring(new AuditLogOptions());
            rag.AddAuditWiring(new AuditLogOptions());
            rag.Services.AddSingleton(auditLog);
        });

        var sp = services.BuildServiceProvider();
        _ = await sp.GetRequiredService<IRagPipeline>()
            .AskAsync("query", cancellationToken: TestContext.Current.CancellationToken);

        await auditLog.Received(1).LogAnswerAsync(Arg.Any<AuditAnswerEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void UsePiiDetection_Twice_EachSanitiserKeepsItsOwnOptions()
    {
        // Both used to take the last registered options, so a second call silently dropped the
        // patterns and the FailOnTimeout of the first (#1359).
        var sp = ServicesWithoutLogging()
            .AddRagNet(rag => rag
                .UsePiiDetection(o =>
                {
                    o.Patterns = [new PiiPattern { Placeholder = "[SLOW]", RegexPattern = "(?:a|aa)+$" }];
                    o.FailOnTimeout = true;
                })
                .UsePiiDetection(o => o.Patterns = [PiiPatterns.Ssn]))
            .BuildServiceProvider();
        var sanitisers = sp.GetServices<IChunkSanitiser>().ToList();
        var metadata = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);

        Assert.Equal(2, sanitisers.Count);
        Assert.Equal("[SLOW]", sanitisers[0].Sanitise("aaa", metadata));
        Assert.Throws<SanitisationFailedException>(() => sanitisers[0].Sanitise(new string('a', 60) + "!", metadata));
        Assert.Equal("[SSN]", sanitisers[1].Sanitise("123-45-6789", metadata));
    }

    [Fact]
    public async Task UsePiiDetection_FailOnTimeout_FailsTheDocumentAndStoresNoChunk()
    {
        var services = ServicesWithoutLogging();
        var sp = services.AddRagNet(rag => rag.UsePiiDetection(o =>
        {
            o.Patterns = [new PiiPattern { Placeholder = "[SLOW]", RegexPattern = "(?:a|aa)+$" }];
            o.FailOnTimeout = true;
        })).BuildServiceProvider();
        using var document = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(new string('a', 60) + "!"));

        var result = await sp.GetRequiredService<IRagPipeline>().IngestAsync(
            document,
            new DocumentMetadata { DocumentId = new DocumentId("doc"), FileName = "a.txt", ContentType = "text/plain" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var error = Assert.IsType<RagError.SanitisationFailed>(result.Error);
        Assert.Contains("a.txt", error.Inner.Message, StringComparison.Ordinal);
        await sp.GetRequiredService<IVectorStore>().DidNotReceiveWithAnyArgs()
            .StoreAsync(default!, TestContext.Current.CancellationToken);
    }
}
