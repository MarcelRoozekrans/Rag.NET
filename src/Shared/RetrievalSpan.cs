using System.Diagnostics;

namespace Rag.NET.Telemetry;

/// <summary>
/// The <c>retrieval</c> span of the GenAI semantic conventions v1.41.0, around one query to a
/// vector store (#1072).
/// </summary>
/// <remarks>
/// Linked into every vector store package, as <see cref="RagTelemetrySource"/> is. It is a child of
/// the store's own <c>ragnet.vectorstore.search</c> span rather than a replacement for it: a span
/// has one name, so renaming that one would take it away from whoever reads it.
/// </remarks>
internal static class RetrievalSpan
{
    private const string Operation = "retrieval";

    /// <summary>Runs <paramref name="search"/> inside a <c>retrieval</c> span.</summary>
    /// <typeparam name="T">What the query returns.</typeparam>
    /// <param name="dataSourceId">The collection, index or table searched. Left out of the span when unknown.</param>
    /// <param name="search">The query to the store.</param>
    /// <returns>What <paramref name="search"/> returned.</returns>
    /// <remarks>
    /// A failure records its exception type and the error status, not its message: a store's message
    /// can repeat the query, a filter value or a document, which no tag may carry.
    /// </remarks>
    internal static async Task<T> TraceAsync<T>(string? dataSourceId, Func<Task<T>> search)
    {
        using var activity = Start(dataSourceId);
        try
        {
            return await search().ConfigureAwait(false);
        }
        catch (Exception ex) when (activity is not null)
        {
            activity.SetTag("error.type", ex.GetType().FullName);
            activity.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }

    private static Activity? Start(string? dataSourceId)
    {
        var source = RagTelemetrySource.ActivitySource;
        if (!source.HasListeners())
            return null;

        var known = !string.IsNullOrWhiteSpace(dataSourceId);
        var activity = source.StartActivity(known ? $"{Operation} {dataSourceId}" : Operation, ActivityKind.Client);
        activity?.SetTag("gen_ai.operation.name", Operation);
        if (known)
            activity?.SetTag("gen_ai.data_source.id", dataSourceId);

        return activity;
    }
}
