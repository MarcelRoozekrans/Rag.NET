namespace Rag.NET.Models;

/// <summary>
/// Discriminated union of all errors that can occur at the Rag.NET facade boundary.
/// Pattern-match with a switch expression to handle specific subtypes.
/// </summary>
public abstract record RagError
{
    /// <summary>One or more input validation rules failed.</summary>
    public sealed record ValidationFailed(IReadOnlyList<ValidationFailure> Failures) : RagError;

    /// <summary>No registered IDocumentParser handles the content type.</summary>
    public sealed record NoParserFound(string ContentType) : RagError;

    /// <summary>An exception was thrown by a storage operation.</summary>
    public sealed record StorageFailed(Exception Inner) : RagError;

    /// <summary>The ingestion stream is not readable.</summary>
    public sealed record NonSeekableStream() : RagError;

    /// <summary>
    /// An HTTP call to an external data provider failed. A response <b>was</b> exchanged;
    /// <paramref name="StatusCode"/> describes that HTTP outcome.
    /// <para>
    /// Usually the status is the one the server returned verbatim. Connectors may also use a
    /// <b>synthetic</b> status when the server answered but the body was unusable — the
    /// convention is <see cref="System.Net.HttpStatusCode.NoContent"/> for a success response
    /// carrying no payload the connector can proceed with (an empty page, an unresolvable id).
    /// Callers must therefore not treat the status as provenance from the origin server; treat
    /// it as this library's classification of the HTTP outcome.
    /// </para>
    /// </summary>
    /// <param name="StatusCode">
    /// The HTTP status describing the outcome — the server's own, or a synthetic status per
    /// the convention above.
    /// </param>
    /// <param name="Content">The response body or an explanatory message, if any.</param>
    public sealed record HttpFailed(System.Net.HttpStatusCode StatusCode, string? Content) : RagError
    {
        /// <summary>
        /// The URL the component requested, when it knew it; otherwise <see langword="null"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// It is the URL that was asked for, before any redirect <see cref="HttpClient"/> followed:
        /// the page a sitemap listed, not the host that finally answered. That is the URL a caller
        /// can look up in its own configuration or in the provider's listing, and every component
        /// that sets it reports it the same way.
        /// </para>
        /// <para>
        /// Set by the web connectors, by <c>IngestFromProviderAsync</c> when a provider threw a
        /// <see cref="ContentFetchException"/>, and by the <c>Rag.NET.Api</c> client. Added so a
        /// caller can tell which page of a sitemap failed without parsing <see cref="Content"/>
        /// (#1299). Other components leave it <see langword="null"/>, so check before using it.
        /// </para>
        /// </remarks>
        public Uri? RequestUri { get; init; }
    }

    /// <summary>
    /// A call to an external service failed <b>before a complete HTTP response was received</b> —
    /// DNS resolution, TLS handshake, socket reset, connection timeout, client-side request
    /// timeout, a response body that stopped arriving, or token acquisition.
    /// <para>
    /// Distinct from <see cref="HttpFailed"/>, where an HTTP exchange did occur and a status
    /// describes its outcome: there is no status here at all, because the server never
    /// answered. Distinct from <see cref="StorageFailed"/>, which covers failures of a
    /// <c>IVectorStore</c>/persistence operation rather than a network transport.
    /// </para>
    /// <para>
    /// Caller cancellation is never reported as a transport failure — an
    /// <see cref="OperationCanceledException"/> raised by the caller's token always
    /// propagates.
    /// </para>
    /// <para>
    /// <b><c>IngestFromProviderAsync</c> names what failed.</b> When fetching an entry's content
    /// fails, <paramref name="Inner"/> is a new exception whose message names the entry id or URL,
    /// with the caught exception as its <see cref="Exception.InnerException"/>. It is of the same
    /// kind: an <see cref="HttpRequestException"/> with the caught one's
    /// <see cref="HttpRequestException.HttpRequestError"/>, or a <see cref="TaskCanceledException"/>
    /// for a timeout, so checks by type still hold. A provider's own
    /// <see cref="ContentFetchException"/> is passed on as it is, since it already names the URL.
    /// Everywhere else, a provider's listing failures included, <paramref name="Inner"/> is the
    /// caught exception itself. Either way the caught exception is on the
    /// <see cref="Exception.InnerException"/> chain that starts at <paramref name="Inner"/>, so
    /// looking for a specific exception type along that chain works before and after this
    /// wrapping was added (#1299).
    /// </para>
    /// </summary>
    /// <param name="Inner">
    /// The transport-level exception that was caught, or on the ingestion path the exception
    /// naming the failed entry that wraps it, as described above.
    /// </param>
    public sealed record TransportFailed(Exception Inner) : RagError;

    /// <summary>
    /// A call to a model failed — a chat completion or an embedding: the provider returned an
    /// error, rate-limited or timed out the request, or answered with something its SDK could not
    /// read.
    /// <para>
    /// Distinct from <see cref="StorageFailed"/>, which covers an <c>IVectorStore</c>/persistence
    /// operation. Before this case existed every non-parser ingestion failure was reported as
    /// <see cref="StorageFailed"/> (#504), so a rate-limited vision model at parse time sent an
    /// operator to inspect a vector store that had not been asked to do anything.
    /// </para>
    /// <para>
    /// Distinct from <see cref="HttpFailed"/> and <see cref="TransportFailed"/> in <i>what</i>
    /// failed rather than in how far it got: those describe a call to a data provider or another
    /// external service, this one a model call — a completion or an embedding. A model failure may be transient — a 429 usually
    /// is, an unreadable response often is — so retrying is frequently the right response, which is
    /// exactly the decision <see cref="StorageFailed"/> made unavailable.
    /// </para>
    /// <para>
    /// Raised only by components that <b>know</b> they called a model: they throw
    /// <see cref="ModelCallException"/> and the pipeline maps it here. Failures from model calls
    /// that do not yet translate still arrive as <see cref="StorageFailed"/> — see
    /// <see cref="ModelCallException"/> for which those are.
    /// </para>
    /// </summary>
    /// <param name="Inner">The model-call exception that was caught.</param>
    public sealed record ModelCallFailed(Exception Inner) : RagError;

    /// <summary>
    /// A call was refused on purpose, so no model was called: a cost budget was spent, or a
    /// decorator such as a benchmark cache opened refuse-on-miss declined to call the model.
    /// <para>
    /// Distinct from <see cref="ModelCallFailed"/>: nothing failed, so retrying or falling back to
    /// another provider is the wrong response. Retrying a spent budget keeps spending past the
    /// limit it exists to enforce. Distinct from <see cref="StorageFailed"/>, which covers an
    /// <c>IVectorStore</c>/persistence operation; before this case existed a refusal was reported
    /// as <see cref="StorageFailed"/>, with the refusal as its <c>Inner</c> (#937).
    /// </para>
    /// </summary>
    /// <param name="Inner">The refusal that was caught, such as a <see cref="BudgetExceededException"/>.</param>
    public sealed record CallRefused(CallRefusedException Inner) : RagError;

    /// <summary>
    /// A sanitiser could not sanitise a text, and is configured to fail the document rather than let
    /// the text through. The text it failed on was not stored.
    /// <para>
    /// The cause is usually a custom PII pattern that timed out with
    /// <c>PiiDetectionOptions.FailOnTimeout</c> on. A stalled machine can cause that, and then a retry
    /// succeeds; when it returns for the same document, the pattern backtracks too much on that text
    /// (#1359).
    /// </para>
    /// </summary>
    /// <param name="Inner">The sanitiser's exception, which names the pattern and the file.</param>
    public sealed record SanitisationFailed(SanitisationFailedException Inner) : RagError;
}
