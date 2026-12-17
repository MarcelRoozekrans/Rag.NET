using System.Net;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.Tests.Models;

public class ContentFetchExceptionTests
{
    private static readonly Uri s_page = new("https://example.com/gone");

    [Fact]
    public void AnHttpErrorStatus_IsKeptAndTheMessageNamesTheUrl()
    {
        var cause = new HttpRequestException(
            "Response status code does not indicate success: 404 (Not Found).", null, HttpStatusCode.NotFound);

        var ex = new ContentFetchException(s_page, cause);

        Assert.Same(s_page, ex.RequestUri);
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal(HttpRequestError.Unknown, ex.HttpRequestError);
        Assert.Equal("https://example.com/gone returned 404.", ex.Message);
        Assert.Same(cause, ex.InnerException);
    }

    [Fact]
    public void AFailureWithoutAResponse_KeepsItsKindAndTheMessageNamesTheUrl()
    {
        var cause = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.");

        var ex = new ContentFetchException(s_page, cause);

        Assert.Null(ex.StatusCode);
        Assert.Equal(HttpRequestError.NameResolutionError, ex.HttpRequestError);
        Assert.Equal("https://example.com/gone could not be fetched: No such host is known.", ex.Message);
        Assert.Same(cause, ex.InnerException);
    }

    [Fact]
    public void IsAnHttpRequestException_SoExistingCatchesStillMatch()
    {
        Exception ex = new ContentFetchException(s_page, new HttpRequestException("x"));

        Assert.IsAssignableFrom<HttpRequestException>(ex);
    }

    [Fact]
    public void ArgumentsAreRequired()
    {
        Assert.Throws<ArgumentNullException>(() => new ContentFetchException(null!, new HttpRequestException("x")));
        Assert.Throws<ArgumentNullException>(() => new ContentFetchException(s_page, null!));
    }
}
