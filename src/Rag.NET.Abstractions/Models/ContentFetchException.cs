namespace Rag.NET.Models;

#pragma warning disable RCS1194 // Implement exception constructors — RequestUri is the point of the
// type; a message-only instance would carry no URL and say nothing an HttpRequestException does not.

/// <summary>
/// Thrown by a data provider's <c>FileEntry.OpenContentAsync</c> when fetching an entry's content
/// over HTTP failed, to say which URL it fetched. <c>IngestFromProviderAsync</c> copies
/// <see cref="RequestUri"/> into <see cref="RagError.HttpFailed.RequestUri"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>It exists because <see cref="HttpRequestException"/> does not carry its URL (#1299).</b> A
/// sitemap page that answered 404 reached the pipeline as "Response status code does not indicate
/// success: 404 (Not Found).", and only the provider that made the request knew which page it was.
/// Like <see cref="ModelCallException"/>, it lets the component with the knowledge pass it on.
/// </para>
/// <para>
/// <b>It is an <see cref="HttpRequestException"/></b>, with the cause's
/// <see cref="HttpRequestException.StatusCode"/> and <see cref="HttpRequestException.HttpRequestError"/>,
/// so a <c>catch</c> or a pattern that matched the cause still matches this. The cause stays
/// reachable as <see cref="Exception.InnerException"/>.
/// </para>
/// <para>
/// <b>Which providers throw this.</b> <c>SitemapDataProvider</c> and <c>RssDataProvider</c>, whose
/// content is fetched when the entry is opened. <c>WebCrawlerDataProvider</c> fetches while it
/// crawls, and reports a failed page as a <see cref="RagError"/> with the URL in
/// <see cref="RagError.HttpFailed.RequestUri"/> directly.
/// </para>
/// </remarks>
public sealed class ContentFetchException : HttpRequestException
{
    /// <summary>Wraps <paramref name="innerException"/>, the failure fetching <paramref name="requestUri"/>.</summary>
    /// <param name="requestUri">The URL whose content could not be fetched.</param>
    /// <param name="innerException">The failure, preserved for diagnosis.</param>
    public ContentFetchException(Uri requestUri, HttpRequestException innerException)
        : base(
            (innerException ?? throw new ArgumentNullException(nameof(innerException))).HttpRequestError,
            MessageFor(requestUri ?? throw new ArgumentNullException(nameof(requestUri)), innerException),
            innerException,
            innerException.StatusCode)
    {
        RequestUri = requestUri;
    }

    /// <summary>
    /// The URL whose content could not be fetched, as requested: before any redirect, the same
    /// way <see cref="RagError.HttpFailed.RequestUri"/> is defined.
    /// </summary>
    public Uri RequestUri { get; }

    private static string MessageFor(Uri requestUri, HttpRequestException innerException) =>
        innerException.StatusCode is { } status
            ? $"{requestUri} returned {(int)status}."
            : $"{requestUri} could not be fetched: {innerException.Message}";
}

#pragma warning restore RCS1194
