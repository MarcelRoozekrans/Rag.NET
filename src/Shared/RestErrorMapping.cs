using System.Runtime.ExceptionServices;
using Rag.NET.Models;
using ZeroAlloc.Rest;

namespace Rag.NET.Rest;

/// <summary>
/// Shared classification of a failed ZeroAlloc.Rest call. Since ZeroAlloc.Rest 2.0 a client returns
/// a refused connection, a timeout and an unreadable body as an <see cref="HttpError"/> instead of
/// throwing, so a status code alone no longer says what happened: it is <c>0</c> without a response.
/// <para>
/// This file lives in <c>src/Shared</c> and is <b>linked</b> into each REST connector rather than
/// published, like <c>GraphErrorMapping.cs</c>: the packages the connectors have in common do not
/// reference ZeroAlloc.Rest.
/// </para>
/// </summary>
internal static class RestErrorMapping
{
    /// <summary>
    /// The error a data provider yields. No response is <see cref="RagError.TransportFailed"/> with
    /// the original exception. A response is <see cref="RagError.HttpFailed"/> with its status, also
    /// when its body could not be read; the message then says why.
    /// </summary>
    /// <param name="error">The failure of the call.</param>
    /// <returns>The error to yield.</returns>
    public static RagError ToRagError(HttpError error)
    {
        if (error.Kind is HttpErrorKind.Transport or HttpErrorKind.Timeout)
            return new RagError.TransportFailed(error.Exception ?? new HttpRequestException(error.Message));

        // Status 0 is a request body the serializer could not write: a defect in the connector, not
        // something the service did.
        if ((int)error.StatusCode == 0)
            ThrowOriginal(error);

        return new RagError.HttpFailed(error.StatusCode, error.Message);
    }

    /// <summary>
    /// Throws the exception behind <paramref name="error"/>, if there is one, for a component whose
    /// contract is to throw. A failure status has none, and returns for the caller to report.
    /// </summary>
    /// <param name="error">The failure of the call.</param>
    public static void ThrowOriginal(HttpError error)
    {
        if (error.Exception is { } exception)
            ExceptionDispatchInfo.Throw(exception);
    }
}
