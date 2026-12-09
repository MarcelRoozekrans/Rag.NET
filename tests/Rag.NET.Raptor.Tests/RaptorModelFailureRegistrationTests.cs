using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Ingestion;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Raptor.Tests;

/// <summary><c>UseRaptor</c>'s half of #1103: the option is validated and the sanitisers reach the behaviour.</summary>
public class RaptorModelFailureRegistrationTests
{
    private readonly RaptorTestContext _helpers = new();

    [Fact]
    public void UseRaptor_UndefinedOnModelFailure_ThrowsAtRegistration()
    {
        var builder = ConfiguredRagBuilder.Create();

        var ex = Assert.Throws<ArgumentException>(() => builder.UseRaptor(o =>
        {
            o.TreeScope = RaptorTreeScope.PerDocument;
            o.OnModelFailure = (ModelFailureHandling)42;
        }));

        Assert.Contains(nameof(RaptorOptions.OnModelFailure), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UseRaptor_PassesTheRegisteredSanitisers_ToTheBehaviour()
    {
        _helpers.SetupChatClient("secret summary");
        _helpers.SetupEmbedder(8);
        var sanitiser = Substitute.For<IChunkSanitiser>();
        sanitiser.Sanitise(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, MetadataValue>>()).Returns("clean");
        var sp = new ServiceCollection()
            .AddSingleton(_helpers.ChatClient)
            .AddSingleton(_helpers.Embedder)
            .AddSingleton(Substitute.For<IVectorStore>())
            .AddSingleton(sanitiser)
            .AddRagNet(rag => rag.UseRaptor(o =>
            {
                o.TreeScope = RaptorTreeScope.PerDocument;
                o.MinChunksForRaptor = 2;
                o.ReducedDimensionality = 2;
                o.MaxTreeDepth = 1;
            }))
            .BuildServiceProvider();
        var ctx = _helpers.CreateContext(chunkCount: 6);

        await sp.GetRequiredService<RaptorIngestionBehavior>().HandleAsync(
            ctx, TestContext.Current.CancellationToken,
            static (c, _) => ValueTask.FromResult(new IngestionResult { DocumentId = c.Metadata.DocumentId, ChunksStored = c.EmbeddedChunks.Count }));

        var summaries = ctx.EmbeddedChunks.Where(c => c.Chunk.Metadata.ContainsKey("raptor_level")).ToList();
        Assert.NotEmpty(summaries);
        Assert.All(summaries, s => Assert.Equal("clean", s.Chunk.Text));
    }
}
