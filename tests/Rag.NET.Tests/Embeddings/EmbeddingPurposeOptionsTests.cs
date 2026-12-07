using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Xunit;

namespace Rag.NET.Tests.Embeddings;

public class EmbeddingPurposeOptionsTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("e5#v2")]
    public void Constructor_RejectsAnEmptyProfileOrOneWithAHash(string profile)
    {
        Assert.Throws<ArgumentException>(() => new EmbeddingPurposeOptions(profile, _ => null));
    }

    [Fact]
    public void Constructor_RejectsANullHook()
    {
        Assert.Throws<ArgumentNullException>(() => new EmbeddingPurposeOptions("e5", null!));
    }

    [Fact]
    public void Constructor_KeepsTheProfileAndTheHook()
    {
        Func<EmbeddingPurpose, EmbeddingGenerationOptions?> hook = _ => null;
        var options = new EmbeddingPurposeOptions("voyage-input-type", hook);

        Assert.Equal("voyage-input-type", options.Profile);
        Assert.Same(hook, options.Hook);
    }

    private static IServiceCollection BaseServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddSingleton(Substitute.For<IVectorStore>());
        services.AddSingleton(Substitute.For<IChatClient>());
        return services;
    }

    [Fact]
    public void WithoutUseEmbeddingPurpose_NoOptionsAreRegistered()
    {
        var sp = BaseServices().AddRagNet(_ => { }).BuildServiceProvider();

        Assert.Null(sp.GetService<EmbeddingPurposeOptions>());
    }

    [Fact]
    public void UseEmbeddingPurpose_RegistersTheProfileAndTheHook()
    {
        var query = new EmbeddingGenerationOptions();
        var sp = BaseServices()
            .AddRagNet(rag => rag.UseEmbeddingPurpose("e5", p => p == EmbeddingPurpose.Query ? query : null))
            .BuildServiceProvider();

        var options = sp.GetRequiredService<EmbeddingPurposeOptions>();
        Assert.Equal("e5", options.Profile);
        Assert.Same(query, options.Hook(EmbeddingPurpose.Query));
        Assert.Null(options.Hook(EmbeddingPurpose.Document));
    }

    [Fact]
    public void UseEmbeddingPurpose_CalledTwice_TheLastCallWins()
    {
        var sp = BaseServices()
            .AddRagNet(rag => rag
                .UseEmbeddingPurpose("first", _ => null)
                .UseEmbeddingPurpose("second", _ => null))
            .BuildServiceProvider();

        Assert.Equal("second", sp.GetRequiredService<EmbeddingPurposeOptions>().Profile);
        Assert.Single(sp.GetServices<EmbeddingPurposeOptions>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("a#b")]
    public void UseEmbeddingPurpose_RejectsAnInvalidProfileAtRegistration(string profile)
    {
        Assert.Throws<ArgumentException>(
            () => BaseServices().AddRagNet(rag => rag.UseEmbeddingPurpose(profile, _ => null)));
    }
}
