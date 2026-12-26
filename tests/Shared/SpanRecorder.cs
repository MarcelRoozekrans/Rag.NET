using System.Collections.Concurrent;
using System.Diagnostics;

namespace Rag.NET.Testing;

/// <summary>
/// Records the spans the <c>Rag.NET</c> source emits while it is in scope, from the calling test
/// only.
/// </summary>
/// <remarks>
/// The source is process-global, so a listener also hears tests that run in parallel. The recorder
/// opens a parent activity and keeps the spans that share its trace id. Linked into the projects that
/// use it, as <c>ContainerImages</c> is.
/// </remarks>
internal sealed class SpanRecorder : IDisposable
{
    private readonly ConcurrentQueue<Activity> _stopped = new();
    private readonly ActivityListener _listener;
    private readonly Activity _parent;

    /// <summary>Starts recording, with a new root activity as the current one.</summary>
    public SpanRecorder()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = static s => string.Equals(s.Name, "Rag.NET", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = _stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
        _parent = new Activity("test-parent").Start();
    }

    /// <summary>The spans that have stopped so far, in the order they stopped.</summary>
    public IReadOnlyList<Activity> Spans => [.. _stopped.Where(a => a.TraceId == _parent.TraceId)];

    /// <inheritdoc/>
    public void Dispose()
    {
        _parent.Dispose();
        _listener.Dispose();
    }
}
