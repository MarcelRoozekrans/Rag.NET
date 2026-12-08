using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Embeddings;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Embeddings;

/// <summary>
/// End to end through AddRagNet (#888): one UseEmbeddingPurpose registration reaches the
/// property-injected ingestion and retrieval behaviours, and the preset hook with
/// <see cref="PrefixEmbeddingGenerator"/> prefixes documents and queries for an e5-style model.
/// </summary>
public class EmbeddingPurposeEndToEndTests
{
    [Fact]
    public async Task ThePresetHook_PrefixesTheStoredChunksAsPassages_AndTheQueryAsAQuery()
    {
        var ct = TestContext.Current.CancellationToken;
        var recorder = new PurposeRecordingEmbeddingGenerator();
        var services = new ServiceCollection();
        services.AddSingleton<IVectorStore>(new InMemoryVectorStore());
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(
            new PrefixEmbeddingGenerator(recorder, queryPrefix: "query: ", documentPrefix: "passage: "));
        services.AddSingleton(Substitute.For<IChatClient>());
        services.AddRagNet(rag => rag.UseEmbeddingPurpose("e5-prefix", PrefixEmbeddingGenerator.PurposeHook));
        await using var sp = services.BuildServiceProvider();
        var pipeline = sp.GetRequiredService<IRagPipeline>();

        using var stream = new MemoryStream("Embeddings need a purpose."u8.ToArray());
        var ingested = await sp.GetRequiredService<IIngestor>().IngestAsync(
            stream,
            new DocumentMetadata { DocumentId = new DocumentId("doc-1"), FileName = "a.txt", ContentType = "text/plain" },
            cancellationToken: ct);
        var retrieved = await pipeline.RetrieveAsync("what do embeddings need?", new RetrievalOptions(), ct);

        Assert.True(ingested.IsSuccess);
        Assert.True(retrieved.IsSuccess);
        var inputs = recorder.Calls.SelectMany(c => c.Inputs).ToList();
        Assert.Contains("passage: Embeddings need a purpose.", inputs, StringComparer.Ordinal);
        Assert.Contains("query: what do embeddings need?", inputs, StringComparer.Ordinal);
        Assert.All(inputs, i => Assert.True(
            i.StartsWith("passage: ", StringComparison.Ordinal) || i.StartsWith("query: ", StringComparison.Ordinal), i));
        Assert.All(recorder.Calls, c => Assert.Null(c.Options));
    }
}
