using Microsoft.Extensions.AI;
using Rag.NET.Embeddings;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Tests.Embeddings;

public class PrefixEmbeddingGeneratorTests
{
    private static (PrefixEmbeddingGenerator Sut, PurposeRecordingEmbeddingGenerator Inner) Create()
    {
        var inner = new PurposeRecordingEmbeddingGenerator();
        return (new PrefixEmbeddingGenerator(inner, queryPrefix: "query: ", documentPrefix: "passage: "), inner);
    }

    [Theory]
    [InlineData(EmbeddingPurpose.Query, "query: ")]
    [InlineData(EmbeddingPurpose.Document, "passage: ")]
    public async Task PrependsThePrefixForThePurpose_KeepingCountAndOrder(EmbeddingPurpose purpose, string prefix)
    {
        var (sut, inner) = Create();

        var result = await sut.GenerateAsync(
            ["b", "a", "c"], PrefixEmbeddingGenerator.PurposeHook(purpose), TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Count);
        Assert.Equal([prefix + "b", prefix + "a", prefix + "c"], Assert.Single(inner.Calls).Inputs);
    }

    [Fact]
    public async Task StripsTheKeyFromACopy_AndLeavesTheCallersOptionsAlone()
    {
        var (sut, inner) = Create();
        var callers = new EmbeddingGenerationOptions
        {
            Dimensions = 256,
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [PrefixEmbeddingGenerator.PurposeKey] = EmbeddingPurpose.Query,
                ["other"] = "kept",
            },
        };

        await sut.GenerateAsync(["a"], callers, TestContext.Current.CancellationToken);

        var passed = Assert.Single(inner.Calls).Options;
        Assert.NotNull(passed);
        Assert.NotSame(callers, passed);
        Assert.Equal(256, passed.Dimensions);
        Assert.False(passed.AdditionalProperties!.ContainsKey(PrefixEmbeddingGenerator.PurposeKey));
        Assert.Equal("kept", passed.AdditionalProperties["other"]);
        Assert.Equal(2, callers.AdditionalProperties.Count);
        Assert.Equal(EmbeddingPurpose.Query, callers.AdditionalProperties[PrefixEmbeddingGenerator.PurposeKey]);
    }

    [Fact]
    public async Task WhenTheKeyWasAllTheOptionsHeld_ItForwardsNoOptions()
    {
        var (sut, inner) = Create();

        await sut.GenerateAsync(
            ["a"], PrefixEmbeddingGenerator.PurposeHook(EmbeddingPurpose.Document), TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(inner.Calls).Options);
    }

    [Fact]
    public async Task WhenTheKeyWasTheOnlyProperty_TheCopyKeepsTheOtherSettings()
    {
        var (sut, inner) = Create();
        var callers = new EmbeddingGenerationOptions
        {
            ModelId = "e5-large",
            AdditionalProperties = new AdditionalPropertiesDictionary { [PrefixEmbeddingGenerator.PurposeKey] = EmbeddingPurpose.Query },
        };

        await sut.GenerateAsync(["a"], callers, TestContext.Current.CancellationToken);

        var passed = Assert.Single(inner.Calls).Options;
        Assert.Equal("e5-large", passed!.ModelId);
        Assert.Null(passed.AdditionalProperties);
    }

    [Fact]
    public async Task WithoutOptions_PassesTheCallThroughUnchanged()
    {
        var (sut, inner) = Create();

        await sut.GenerateAsync(["a", "b"], options: null, TestContext.Current.CancellationToken);

        var call = Assert.Single(inner.Calls);
        Assert.Equal(["a", "b"], call.Inputs);
        Assert.Null(call.Options);
    }

    [Fact]
    public async Task WithoutTheKey_PassesTheCallersOptionsThroughUnchanged()
    {
        var (sut, inner) = Create();
        var callers = new EmbeddingGenerationOptions { Dimensions = 64 };

        await sut.GenerateAsync(["a"], callers, TestContext.Current.CancellationToken);

        var call = Assert.Single(inner.Calls);
        Assert.Equal(["a"], call.Inputs);
        Assert.Same(callers, call.Options);
    }

    [Fact]
    public void ThePresetHook_ReturnsOneCachedInstancePerPurpose()
    {
        Assert.Same(
            PrefixEmbeddingGenerator.PurposeHook(EmbeddingPurpose.Query),
            PrefixEmbeddingGenerator.PurposeHook(EmbeddingPurpose.Query));
        Assert.NotSame(
            PrefixEmbeddingGenerator.PurposeHook(EmbeddingPurpose.Query),
            PrefixEmbeddingGenerator.PurposeHook(EmbeddingPurpose.Document));
    }

    [Fact]
    public void RejectsNullPrefixes()
    {
        var inner = new PurposeRecordingEmbeddingGenerator();

        Assert.Throws<ArgumentNullException>(() => new PrefixEmbeddingGenerator(inner, null!, "passage: "));
        Assert.Throws<ArgumentNullException>(() => new PrefixEmbeddingGenerator(inner, "query: ", null!));
    }
}
