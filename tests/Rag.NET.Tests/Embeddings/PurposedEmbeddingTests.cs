using Microsoft.Extensions.AI;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Xunit;

namespace Rag.NET.Tests.Embeddings;

public class PurposedEmbeddingTests
{
    [Fact]
    public async Task WithoutOptions_PassesNullAndMakesOneCall()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();

        var result = await embedder.EmbedAsync(["a", "b"], EmbeddingPurpose.Document, purposes: null, CancellationToken.None);

        Assert.Equal(2, result.Count);
        var call = Assert.Single(embedder.Calls);
        Assert.Equal(["a", "b"], call.Inputs);
        Assert.Null(call.Options);
    }

    [Theory]
    [InlineData(EmbeddingPurpose.Query)]
    [InlineData(EmbeddingPurpose.Document)]
    public async Task WithAHook_PassesTheHooksInstanceForThePurpose(EmbeddingPurpose purpose)
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var expected = purpose == EmbeddingPurpose.Query ? PurposeHooks.Query : PurposeHooks.Document;

        await embedder.EmbedAsync(["a"], purpose, PurposeHooks.Options(), CancellationToken.None);

        Assert.Same(expected, Assert.Single(embedder.Calls).Options);
    }

    [Fact]
    public async Task WithAHook_DoesNotMutateTheHooksInstance()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var cached = new EmbeddingGenerationOptions
        {
            ModelId = "m",
            AdditionalProperties = new AdditionalPropertiesDictionary { ["input_type"] = "query" },
        };
        var purposes = new EmbeddingPurposeOptions("p", _ => cached);

        await embedder.EmbedAsync(["a"], EmbeddingPurpose.Query, purposes, CancellationToken.None);
        await embedder.EmbedAsync(["b"], EmbeddingPurpose.Document, purposes, CancellationToken.None);

        Assert.Equal("m", cached.ModelId);
        Assert.Null(cached.Dimensions);
        Assert.Equal("query", Assert.Single(cached.AdditionalProperties!).Value);
    }

    [Fact]
    public async Task AHookThatThrows_FailsTheCall()
    {
        var embedder = new PurposeRecordingEmbeddingGenerator();
        var purposes = new EmbeddingPurposeOptions("p", _ => throw new InvalidOperationException("hook"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => embedder.EmbedAsync(["a"], EmbeddingPurpose.Query, purposes, CancellationToken.None));

        Assert.Equal("hook", ex.Message);
        Assert.Empty(embedder.Calls);
    }
}
