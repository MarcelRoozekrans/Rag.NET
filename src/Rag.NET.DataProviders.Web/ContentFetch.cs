using Rag.NET.Models;

namespace Rag.NET.DataProviders.Web;

/// <summary>The content fetch behind a sitemap or feed entry's <c>OpenContentAsync</c>.</summary>
internal static class ContentFetch
{
    /// <summary>
    /// Downloads <paramref name="url"/> into a seekable buffer.
    /// </summary>
    /// <exception cref="ContentFetchException">
    /// The request failed or answered with an error status. It names the URL, which
    /// <see cref="HttpRequestException"/> does not, so the run's error says which page it was (#1299).
    /// </exception>
    public static async Task<Stream> GetBufferedContentAsync(
        this HttpClient httpClient, string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await httpClient
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            _ = response.EnsureSuccessStatusCode();
            var buffer = new MemoryStream();
            await response.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            buffer.Position = 0;
            return buffer;
        }
        catch (HttpRequestException ex)
        {
            throw new ContentFetchException(Resolve(httpClient, url), ex);
        }
    }

    // The URL as HttpClient sends it: relative to BaseAddress when it is relative.
    private static Uri Resolve(HttpClient httpClient, string url)
    {
        var uri = new Uri(url, UriKind.RelativeOrAbsolute);
        return uri.IsAbsoluteUri || httpClient.BaseAddress is null ? uri : new Uri(httpClient.BaseAddress, uri);
    }
}
