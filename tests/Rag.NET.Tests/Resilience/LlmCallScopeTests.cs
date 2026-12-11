using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Tests.Resilience;

public sealed class LlmCallScopeTests
{
    [Fact]
    public void Current_IsNull_OutsideAnyScope()
    {
        Assert.Null(LlmCallScope.Current);
    }

    [Fact]
    public void BeginQuery_OpensAQueryScope_AndDisposeRestoresTheParent()
    {
        using (LlmCallScope.BeginQuery(maxCalls: 3, maxTokens: 100))
        {
            var scope = LlmCallScope.Current;
            Assert.NotNull(scope);
            Assert.Equal(LlmCallScopeKind.Query, scope.Kind);
            Assert.Equal(3, scope.MaxCalls);
            Assert.Equal(100, scope.MaxTokens);
        }

        Assert.Null(LlmCallScope.Current);
    }

    [Fact]
    public void BeginQuery_InsideAQueryScope_JoinsIt_AndIgnoresItsOverride()
    {
        using (LlmCallScope.BeginQuery(maxCalls: 3))
        {
            var outer = LlmCallScope.Current;
            using (LlmCallScope.BeginQuery(maxCalls: 50))
            {
                Assert.Same(outer, LlmCallScope.Current);
            }

            // The joined handle's dispose must not close the outer scope.
            Assert.Same(outer, LlmCallScope.Current);
        }
    }

    [Fact]
    public void BeginDocument_InsideAQueryScope_OpensAFreshScope()
    {
        using (LlmCallScope.BeginQuery())
        {
            var query = LlmCallScope.Current;
            using (LlmCallScope.BeginDocument())
            {
                Assert.NotSame(query, LlmCallScope.Current);
                Assert.Equal(LlmCallScopeKind.Document, LlmCallScope.Current!.Kind);
            }

            Assert.Same(query, LlmCallScope.Current);
        }
    }

    [Fact]
    public void BeginQuery_InsideADocumentScope_OpensAFreshScope()
    {
        using (LlmCallScope.BeginDocument())
        {
            var document = LlmCallScope.Current;
            using (LlmCallScope.BeginQuery())
            {
                Assert.NotSame(document, LlmCallScope.Current);
                Assert.Equal(LlmCallScopeKind.Query, LlmCallScope.Current!.Kind);
            }
        }
    }

    [Fact]
    public void BeginDocument_InsideADocumentScope_OpensAFreshScope()
    {
        using (LlmCallScope.BeginDocument())
        {
            var outer = LlmCallScope.Current;
            using (LlmCallScope.BeginDocument())
            {
                Assert.NotSame(outer, LlmCallScope.Current);
            }
        }
    }

    [Fact]
    public void BeginAnswer_InsideAQueryScope_OpensAFreshUncappedScope()
    {
        using (LlmCallScope.BeginQuery(maxCalls: 1))
        {
            using (LlmCallScope.BeginAnswer())
            {
                var answer = LlmCallScope.Current!;
                Assert.Equal(LlmCallScopeKind.Answer, answer.Kind);
                Assert.Null(answer.MaxCalls);
                Assert.Null(answer.MaxTokens);
            }
        }
    }

    [Fact]
    public void BeginUncapped_JoinsAnyOpenScope_SoItNeverLiftsACap()
    {
        using (LlmCallScope.BeginDocument(maxCalls: 2))
        {
            var document = LlmCallScope.Current;
            using (LlmCallScope.BeginUncapped())
            {
                Assert.Same(document, LlmCallScope.Current);
            }

            Assert.Same(document, LlmCallScope.Current);
        }
    }

    [Fact]
    public void BeginUncapped_OutsideAnyScope_OpensOne()
    {
        using (LlmCallScope.BeginUncapped())
        {
            Assert.Equal(LlmCallScopeKind.Uncapped, LlmCallScope.Current!.Kind);
        }

        Assert.Null(LlmCallScope.Current);
    }

    [Fact]
    public void Begin_RejectsNegativeCaps()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LlmCallScope.BeginQuery(maxCalls: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LlmCallScope.BeginDocument(maxTokens: -1));
    }

    [Fact]
    public async Task Scope_FlowsIntoChildTasks()
    {
        using (LlmCallScope.BeginQuery())
        {
            var outer = LlmCallScope.Current;
            var seen = await Task.Run(() => LlmCallScope.Current);
            Assert.Same(outer, seen);
        }
    }

    [Fact]
    public void Enter_ReinstatesAScope_AndRestoresTheCallerOnDispose()
    {
        LlmCallScope scope;
        using (LlmCallScope.BeginAnswer())
        {
            scope = LlmCallScope.Current!;
        }

        Assert.Null(LlmCallScope.Current);
        using (LlmCallScope.Enter(scope))
        {
            Assert.Same(scope, LlmCallScope.Current);
        }

        Assert.Null(LlmCallScope.Current);
    }

    [Fact]
    public void TryReserveCall_StopsAtTheLimit_AndCountsSpentCalls()
    {
        using (LlmCallScope.BeginQuery())
        {
            var scope = LlmCallScope.Current!;
            Assert.True(scope.TryReserveCall(2));
            Assert.True(scope.TryReserveCall(2));
            Assert.False(scope.TryReserveCall(2));
            Assert.Equal(2, scope.CallsSpent);
            Assert.Equal(2, scope.CallLimit);
        }
    }

    [Fact]
    public void TryReserveCall_WithoutALimit_AlwaysSucceeds()
    {
        using (LlmCallScope.BeginQuery())
        {
            var scope = LlmCallScope.Current!;
            for (var i = 0; i < 10; i++)
                Assert.True(scope.TryReserveCall(null));
            Assert.Equal(10, scope.CallsSpent);
            Assert.Null(scope.CallLimit);
        }
    }

    [Fact]
    public async Task TryReserveCall_UnderConcurrency_NeverExceedsTheLimit()
    {
        using (LlmCallScope.BeginQuery())
        {
            var scope = LlmCallScope.Current!;
            var results = await Task.WhenAll(Enumerable.Range(0, 64)
                .Select(_ => Task.Run(() => scope.TryReserveCall(5))));

            Assert.Equal(5, results.Count(r => r));
            Assert.Equal(5, scope.CallsSpent);
        }
    }

    [Fact]
    public void RecordTokens_Accumulates()
    {
        using (LlmCallScope.BeginDocument())
        {
            var scope = LlmCallScope.Current!;
            scope.RecordTokens(40);
            scope.RecordTokens(2);
            Assert.Equal(42, scope.TokensSpent);
        }
    }
}
