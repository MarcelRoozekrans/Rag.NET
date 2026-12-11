using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Resilience;
using Xunit;

namespace Rag.NET.Tests.DependencyInjection;

public sealed class UseCallBudgetsTests
{
    private static IChatClient RespondingChatClient()
    {
        var client = Substitute.For<IChatClient>();
        client.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        return client;
    }

    [Fact]
    public async Task UseCallBudgets_DecoratesTheChatClient_AndRegistersTheOptions()
    {
        var sp = new ServiceCollection()
            .AddRagNet(rag =>
            {
                rag.Services.AddSingleton(RespondingChatClient());
                rag.UseCallBudgets(b => b.MaxCallsPerQuery = 1);
            })
            .BuildServiceProvider();

        var client = sp.GetRequiredService<IChatClient>();
        Assert.NotNull(client.GetService<CallBudgetChatClient>());
        Assert.Equal(1, sp.GetRequiredService<CallBudgetOptions>().MaxCallsPerQuery);

        using (LlmCallScope.BeginQuery())
        {
            await client.GetResponseAsync("a", cancellationToken: TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<CallBudgetExhaustedException>(
                () => client.GetResponseAsync("b", cancellationToken: TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task UseCallBudgets_IsIdempotent_FirstWins()
    {
        var sp = new ServiceCollection()
            .AddRagNet(rag =>
            {
                rag.Services.AddSingleton(RespondingChatClient());
                rag.UseCallBudgets(b => b.MaxCallsPerQuery = 1);
                rag.UseCallBudgets(b => b.MaxCallsPerQuery = 5);
            })
            .BuildServiceProvider();

        var client = sp.GetRequiredService<IChatClient>();
        Assert.Equal(1, sp.GetRequiredService<CallBudgetOptions>().MaxCallsPerQuery);

        using (LlmCallScope.BeginQuery())
        {
            // Stacked decorators would each count the call and refuse the first one.
            await client.GetResponseAsync("a", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, LlmCallScope.Current!.CallsSpent);
        }
    }

    [Fact]
    public void UseCallBudgets_WithoutAChatClient_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddRagNet(rag => rag.UseCallBudgets(b => b.MaxCallsPerQuery = 1)));

        Assert.Contains("IChatClient", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UseCallBudgets_BeforeTheChatClientIsReplaced_FailsAtResolution()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IVectorStore>());
        services.AddSingleton(Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>());
        services.AddRagNet(rag =>
        {
            rag.Services.AddSingleton(RespondingChatClient());
            rag.UseCallBudgets(b => b.MaxCallsPerQuery = 1);
        });

        services.AddSingleton(RespondingChatClient());

        var sp = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<IRagPipeline>());
        Assert.Contains("UseCallBudgets", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1, null, null, null)]
    [InlineData(null, -1, null, null)]
    [InlineData(null, null, -1, null)]
    [InlineData(null, null, null, -1)]
    public void UseCallBudgets_RejectsANegativeCap(int? callsPerQuery, int? tokensPerQuery, int? callsPerDocument, int? tokensPerDocument)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddRagNet(rag =>
            {
                rag.Services.AddSingleton(RespondingChatClient());
                rag.UseCallBudgets(b =>
                {
                    b.MaxCallsPerQuery = callsPerQuery;
                    b.MaxTokensPerQuery = tokensPerQuery;
                    b.MaxCallsPerDocument = callsPerDocument;
                    b.MaxTokensPerDocument = tokensPerDocument;
                });
            }));
    }

    [Fact]
    public void UseCallBudgets_RejectsANullConfigure()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ServiceCollection().AddRagNet(rag => rag.UseCallBudgets(null!)));
    }
}
