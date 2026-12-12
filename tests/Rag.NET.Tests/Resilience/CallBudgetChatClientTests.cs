using Microsoft.Extensions.AI;
using NSubstitute;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Resilience;
using Xunit;

namespace Rag.NET.Tests.Resilience;

public sealed class CallBudgetChatClientTests
{
    private static IList<ChatMessage> Messages(string text) => [new ChatMessage(ChatRole.User, text)];

    private static IChatClient RespondingInner(UsageDetails? usage = null)
    {
        var inner = Substitute.For<IChatClient>();
        inner.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) { Usage = usage });
        return inner;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> YieldUpdates(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task QueryScope_RefusesTheCallAfterMaxCallsPerQuery()
    {
        var inner = RespondingInner();
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions { MaxCallsPerQuery = 2 });

        using (LlmCallScope.BeginQuery())
        {
            await sut.GetResponseAsync(Messages("a"), cancellationToken: Ct);
            await sut.GetResponseAsync(Messages("b"), cancellationToken: Ct);

            var ex = await Assert.ThrowsAsync<CallBudgetExhaustedException>(
                () => sut.GetResponseAsync(Messages("c"), cancellationToken: Ct));
            Assert.Equal(LlmCallScopeKind.Query, ex.ScopeKind);
            Assert.Equal(CallBudgetLimit.Calls, ex.Limit);
            Assert.Equal(2, ex.LimitValue);
            Assert.Equal(2, ex.Spent);
            Assert.True(ex.AllowsDegradation);
        }

        await inner.Received(2).GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DocumentScope_UsesMaxCallsPerDocument_AndTheNextDocumentStartsFresh()
    {
        var sut = new CallBudgetChatClient(RespondingInner(), new CallBudgetOptions { MaxCallsPerDocument = 1, MaxCallsPerQuery = 50 });

        using (LlmCallScope.BeginDocument())
        {
            await sut.GetResponseAsync(Messages("a"), cancellationToken: Ct);
            var ex = await Assert.ThrowsAsync<CallBudgetExhaustedException>(
                () => sut.GetResponseAsync(Messages("b"), cancellationToken: Ct));
            Assert.Equal(LlmCallScopeKind.Document, ex.ScopeKind);
        }

        using (LlmCallScope.BeginDocument())
        {
            await sut.GetResponseAsync(Messages("c"), cancellationToken: Ct);
        }
    }

    [Fact]
    public async Task ScopeOverride_ReplacesTheRegisteredDefault()
    {
        var sut = new CallBudgetChatClient(RespondingInner(), new CallBudgetOptions { MaxCallsPerQuery = 1 });

        using (LlmCallScope.BeginQuery(maxCalls: 3))
        {
            for (var i = 0; i < 3; i++)
                await sut.GetResponseAsync(Messages("a"), cancellationToken: Ct);
            await Assert.ThrowsAsync<CallBudgetExhaustedException>(
                () => sut.GetResponseAsync(Messages("b"), cancellationToken: Ct));
        }
    }

    [Theory]
    [InlineData(LlmCallScopeKind.Answer)]
    [InlineData(LlmCallScopeKind.Uncapped)]
    public async Task UncappedScopes_AreNeverRefused(LlmCallScopeKind kind)
    {
        var sut = new CallBudgetChatClient(RespondingInner(), new CallBudgetOptions
        {
            MaxCallsPerQuery = 0,
            MaxCallsPerDocument = 0,
            Strict = true,
        });

        using (kind == LlmCallScopeKind.Answer ? LlmCallScope.BeginAnswer() : LlmCallScope.BeginUncapped())
        {
            for (var i = 0; i < 5; i++)
                await sut.GetResponseAsync(Messages("a"), cancellationToken: Ct);
            Assert.Equal(5, LlmCallScope.Current!.CallsSpent);
        }
    }

    [Fact]
    public async Task ZeroCap_RefusesEveryCall()
    {
        var inner = RespondingInner();
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions { MaxCallsPerQuery = 0 });

        using (LlmCallScope.BeginQuery())
        {
            await Assert.ThrowsAsync<CallBudgetExhaustedException>(
                () => sut.GetResponseAsync(Messages("a"), cancellationToken: Ct));
        }

        await inner.DidNotReceive().GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoScope_NotStrict_CallRunsUncounted()
    {
        var inner = RespondingInner();
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions { MaxCallsPerQuery = 0 });

        await sut.GetResponseAsync(Messages("a"), cancellationToken: Ct);

        await inner.Received(1).GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoScope_Strict_RefusesWithANonDegradableRefusal()
    {
        var inner = RespondingInner();
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions { Strict = true });

        var ex = await Assert.ThrowsAsync<UnbudgetedCallException>(
            () => sut.GetResponseAsync(Messages("a"), cancellationToken: Ct));
        Assert.False(ex.AllowsDegradation);
        Assert.Contains("LlmCallScope", ex.Message, StringComparison.Ordinal);

        await inner.DidNotReceive().GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NoScope_Strict_RefusesAStream()
    {
        var sut = new CallBudgetChatClient(RespondingInner(), new CallBudgetOptions { Strict = true });

        await Assert.ThrowsAsync<UnbudgetedCallException>(async () =>
        {
            await foreach (var _ in sut.GetStreamingResponseAsync(Messages("a"), cancellationToken: Ct))
            {
            }
        });
    }

    [Fact]
    public async Task TokenCap_UsesReportedUsage_AndRefusesOnceReached()
    {
        var sut = new CallBudgetChatClient(
            RespondingInner(new UsageDetails { InputTokenCount = 60, OutputTokenCount = 40, TotalTokenCount = 100 }),
            new CallBudgetOptions { MaxTokensPerDocument = 150 });

        using (LlmCallScope.BeginDocument())
        {
            await sut.GetResponseAsync(Messages("a"), cancellationToken: Ct);
            Assert.Equal(100, LlmCallScope.Current!.TokensSpent);

            // 100 < 150, so the second call is admitted and overshoots to 200.
            await sut.GetResponseAsync(Messages("b"), cancellationToken: Ct);
            Assert.Equal(200, LlmCallScope.Current!.TokensSpent);

            var ex = await Assert.ThrowsAsync<CallBudgetExhaustedException>(
                () => sut.GetResponseAsync(Messages("c"), cancellationToken: Ct));
            Assert.Equal(CallBudgetLimit.Tokens, ex.Limit);
            Assert.Equal(150, ex.LimitValue);
            Assert.Equal(200, ex.Spent);
            Assert.Equal(150, LlmCallScope.Current!.TokenLimit);
        }
    }

    [Fact]
    public async Task TokenCount_FallsBackToInputPlusOutput_ThenToAnEstimate()
    {
        var reported = new CallBudgetChatClient(
            RespondingInner(new UsageDetails { InputTokenCount = 7, OutputTokenCount = 3 }),
            new CallBudgetOptions());
        var estimated = new CallBudgetChatClient(RespondingInner(), new CallBudgetOptions());

        using (LlmCallScope.BeginQuery())
        {
            await reported.GetResponseAsync(Messages("a"), cancellationToken: Ct);
            Assert.Equal(10, LlmCallScope.Current!.TokensSpent);
        }

        using (LlmCallScope.BeginQuery())
        {
            await estimated.GetResponseAsync(Messages("hello world"), cancellationToken: Ct);
            Assert.True(LlmCallScope.Current!.TokensSpent > 0);
        }
    }

    [Fact]
    public async Task Stream_CountsAsOneCall_AndRecordsItsTokensWhenItCompletes()
    {
        var inner = Substitute.For<IChatClient>();
        inner.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => YieldUpdates(
                new ChatResponseUpdate(ChatRole.Assistant, "he"),
                new ChatResponseUpdate(ChatRole.Assistant, "llo"),
                new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { TotalTokenCount = 12 })] }));
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions { MaxCallsPerQuery = 1 });

        using (LlmCallScope.BeginQuery())
        {
            var updates = new List<string>();
            await foreach (var update in sut.GetStreamingResponseAsync(Messages("a"), cancellationToken: Ct))
                updates.Add(update.Text);

            Assert.Equal("hello", string.Concat(updates));
            Assert.Equal(1, LlmCallScope.Current!.CallsSpent);
            Assert.Equal(12, LlmCallScope.Current!.TokensSpent);

            await Assert.ThrowsAsync<CallBudgetExhaustedException>(async () =>
            {
                await foreach (var _ in sut.GetStreamingResponseAsync(Messages("b"), cancellationToken: Ct))
                {
                }
            });
        }
    }

    [Fact]
    public async Task Stream_AddsEveryUsageReport()
    {
        var inner = Substitute.For<IChatClient>();
        inner.GetStreamingResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ => YieldUpdates(
                new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { TotalTokenCount = 8 })] },
                new ChatResponseUpdate { Contents = [new UsageContent(new UsageDetails { TotalTokenCount = 8 })] }));
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions { MaxTokensPerQuery = 12 });

        using (LlmCallScope.BeginQuery())
        {
            await foreach (var _ in sut.GetStreamingResponseAsync(Messages("a"), cancellationToken: Ct))
            {
            }

            Assert.Equal(16, LlmCallScope.Current!.TokensSpent);
            await Assert.ThrowsAsync<CallBudgetExhaustedException>(() => sut.GetResponseAsync(Messages("b"), cancellationToken: Ct));
        }
    }

    [Fact]
    public async Task FailedCall_StillCounts()
    {
        var inner = Substitute.For<IChatClient>();
        inner.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions?>(), Arg.Any<CancellationToken>())
            .Returns<ChatResponse>(_ => throw new HttpRequestException("boom"));
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions { MaxCallsPerQuery = 1 });

        using (LlmCallScope.BeginQuery())
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => sut.GetResponseAsync(Messages("a"), cancellationToken: Ct));
            await Assert.ThrowsAsync<CallBudgetExhaustedException>(() => sut.GetResponseAsync(Messages("b"), cancellationToken: Ct));
        }
    }

    [Fact]
    public void BudgetExceededException_StillDoesNotAllowDegradation()
    {
        var ex = new BudgetExceededException(CostWindow.Day, 1m, 1m);
        Assert.False(ex.AllowsDegradation);
        Assert.False(new CallRefusedException().AllowsDegradation);
    }

    [Fact]
    public void GetService_ReturnsItself_AndDelegatesOtherwise()
    {
        var inner = RespondingInner();
        var sut = new CallBudgetChatClient(inner, new CallBudgetOptions());
        Assert.Same(sut, sut.GetService(typeof(CallBudgetChatClient)));
        _ = sut.GetService(typeof(string));
        inner.Received(1).GetService(typeof(string), null);
    }
}
