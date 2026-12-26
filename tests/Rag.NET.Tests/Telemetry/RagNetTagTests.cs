using System.Diagnostics;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Models;
using Rag.NET.Resilience;
using Rag.NET.Telemetry;
using Xunit;

namespace Rag.NET.Tests.Telemetry;

/// <summary>
/// Until 4.0.0 every attribute and metric tag Rag.NET defines is emitted under two names: with the
/// <c>ragnet.</c> prefix, and as it was before the prefix (#1072).
/// </summary>
[Collection("Telemetry")]
public sealed class RagNetTagTests
{
    [Fact]
    public void SpanAttribute_IsSetUnderBothNames()
    {
        using var activity = new Activity("test");

        activity.SetRagNetTag("ragnet.document.id", "doc-1");

        Assert.Equal("doc-1", activity.GetTagItem("ragnet.document.id"));
        Assert.Equal("doc-1", activity.GetTagItem("document.id"));
    }

    [Theory]
    [InlineData(CostKind.Chat, "chat", "chat")]
    [InlineData(CostKind.Embedding, "embedding", "embeddings")]
    public async Task TokenAndCostMetrics_CarryBothNames(CostKind kind, string surface, string operation)
    {
        using var tokens = new MetricCollector<long>(RagTelemetry.Meter, "ragnet.llm.tokens");
        using var cost = new MetricCollector<double>(RagTelemetry.Meter, "ragnet.llm.cost");

        // Amounts no other test uses, because the meter is process-global.
        await CostAccounting.RecordAsync(
            new InMemoryCostLedger(),
            new CostEntry { Kind = kind, InputTokens = 770_011, OutputTokens = 770_012, Cost = 7.7m },
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        var input = Assert.Single(tokens.GetMeasurementSnapshot(), m => m.Value == 770_011).Tags;
        var output = Assert.Single(tokens.GetMeasurementSnapshot(), m => m.Value == 770_012).Tags;
        var spend = Assert.Single(cost.GetMeasurementSnapshot(), m => m.Value == 7.7).Tags;

        foreach (var tags in new[] { input, output, spend })
        {
            Assert.Equal(surface, tags["ragnet.surface"]);
            Assert.Equal(surface, tags["surface"]);
            Assert.Equal(operation, tags["gen_ai.operation.name"]);
        }

        Assert.Equal("in", input["ragnet.direction"]);
        Assert.Equal("in", input["direction"]);
        Assert.Equal("input", input["gen_ai.token.type"]);
        Assert.Equal("out", output["ragnet.direction"]);
        Assert.Equal("out", output["direction"]);
        Assert.Equal("output", output["gen_ai.token.type"]);
        Assert.False(spend.ContainsKey("ragnet.direction"));
    }

    [Fact]
    public async Task RateLimitWait_CarriesBothNames()
    {
        // A surface no other test uses, because the meter is process-global.
        using var waits = new MetricCollector<double>(RagTelemetry.Meter, "ragnet.ratelimit.wait.duration");
        using var limiter = new TokenBucketRateLimiterAdapter(60, "tag-test");

        await limiter.AcquireAsync(cancellationToken: TestContext.Current.CancellationToken);

        var tags = Assert.Single(
            waits.GetMeasurementSnapshot(), m => Equals(m.Tags["surface"], "tag-test")).Tags;
        Assert.Equal("tag-test", tags["ragnet.surface"]);
        Assert.Equal("granted", tags["ragnet.outcome"]);
        Assert.Equal("granted", tags["outcome"]);
    }
}
