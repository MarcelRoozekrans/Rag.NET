using Rag.NET.Telemetry;
using Xunit;

namespace Rag.NET.Tests.Telemetry;

/// <summary>
/// The public names against what core emits on. <c>RagTelemetrySource</c> keeps its own literal,
/// because one assembly that links it does not reference <c>Rag.NET.Abstractions</c>, so nothing but
/// a test ties the two together. A mismatch would leave a host subscribed to silence.
/// </summary>
public sealed class RagNetTelemetryNamesTests
{
    [Fact]
    public void TheNamesAreTheOnesCoreEmitsOn()
    {
        Assert.Equal(RagNetTelemetryNames.ActivitySource, RagTelemetry.ActivitySource.Name);
        Assert.Equal(RagNetTelemetryNames.Meter, RagTelemetry.Meter.Name);
    }

    /// <summary>Hosts have these in configuration and dashboards, so a change breaks them.</summary>
    [Fact]
    public void TheValuesDoNotChange()
    {
        Assert.Equal("Rag.NET", RagNetTelemetryNames.ActivitySource);
        Assert.Equal("Rag.NET", RagNetTelemetryNames.Meter);
        Assert.Equal("Rag.NET.Evaluation", RagNetTelemetryNames.EvaluationMeter);
    }
}
