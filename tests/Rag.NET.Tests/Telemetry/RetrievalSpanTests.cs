using System.Diagnostics;
using Rag.NET.Telemetry;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.Tests.Telemetry;

/// <summary>
/// The span every vector store package wraps its query in, compiled into this project from
/// <c>src/Shared</c>. The Docker suites prove that each store uses it.
/// </summary>
[Collection("Telemetry")]
public sealed class RetrievalSpanTests
{
    [Fact]
    public async Task KnownDataSource_IsInTheNameAndTheAttribute()
    {
        using var recorder = new SpanRecorder();

        var result = await RetrievalSpan.TraceAsync("manuals", () => Task.FromResult(42));

        Assert.Equal(42, result);
        var span = Assert.Single(recorder.Spans);
        Assert.Equal("retrieval manuals", span.DisplayName);
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal("retrieval", span.GetTagItem("gen_ai.operation.name"));
        Assert.Equal("manuals", span.GetTagItem("gen_ai.data_source.id"));
        Assert.Equal(ActivityStatusCode.Unset, span.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task UnknownDataSource_IsLeftOut(string? dataSourceId)
    {
        using var recorder = new SpanRecorder();

        await RetrievalSpan.TraceAsync(dataSourceId, () => Task.FromResult(42));

        var span = Assert.Single(recorder.Spans);
        Assert.Equal("retrieval", span.DisplayName);
        Assert.Null(span.GetTagItem("gen_ai.data_source.id"));
    }

    [Fact]
    public async Task FailedQuery_RecordsTheErrorAndRethrows()
    {
        using var recorder = new SpanRecorder();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            RetrievalSpan.TraceAsync<int>("manuals", () => throw new TimeoutException("too slow")));

        var span = Assert.Single(recorder.Spans);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("too slow", span.StatusDescription);
        Assert.Equal("System.TimeoutException", span.GetTagItem("error.type"));
    }
}
