namespace Rag.NET.Telemetry;

/// <summary>
/// The names Rag.NET emits its traces and metrics under, for a host that configures OpenTelemetry,
/// or any other listener, itself.
/// </summary>
/// <remarks>
/// The <c>Rag.NET.Telemetry</c> package subscribes to all of them in one call. A host that cannot
/// take that package, for example because it is on another OpenTelemetry version, adds these to its
/// own setup. There are two meters: a host that adds only <see cref="Meter"/> misses the
/// shadow-capture counters.
/// </remarks>
public static class RagNetTelemetryNames
{
    /// <summary>
    /// The <see cref="System.Diagnostics.ActivitySource"/> that core and every other Rag.NET package
    /// create their spans on.
    /// </summary>
    public const string ActivitySource = "Rag.NET";

    /// <summary>The <see cref="System.Diagnostics.Metrics.Meter"/> with the pipeline's metrics.</summary>
    public const string Meter = "Rag.NET";

    /// <summary>
    /// The <see cref="System.Diagnostics.Metrics.Meter"/> with the shadow-capture counters of
    /// <c>Rag.NET.Evaluation</c>. It is separate because that package does not depend on core.
    /// </summary>
    public const string EvaluationMeter = "Rag.NET.Evaluation";
}
