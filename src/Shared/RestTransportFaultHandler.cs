using Polly;
using Polly.Timeout;

namespace Rag.NET.Rest;

/// <summary>
/// Turns what the resilience handler throws when it gives up into what <see cref="HttpClient"/>
/// itself would throw, because ZeroAlloc.Rest returns only those as a failed result. Without it a
/// timeout of <c>AddStandardResilienceHandler</c>, which comes before <see cref="HttpClient.Timeout"/>,
/// or an open circuit would escape a data provider's listing as a Polly exception.
/// <para>
/// Add it before the resilience handler, so that it wraps it. Linked into each REST data provider,
/// like <c>RestErrorMapping.cs</c>.
/// </para>
/// </summary>
internal sealed class RestTransportFaultHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutRejectedException ex)
        {
            // The shape HttpClient.Timeout has: a cancellation around a TimeoutException.
            throw new TaskCanceledException(ex.Message, new TimeoutException(ex.Message, ex));
        }
        catch (ExecutionRejectedException ex)
        {
            throw new HttpRequestException(ex.Message, ex);
        }
    }
}
