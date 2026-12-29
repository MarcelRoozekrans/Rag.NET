using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Rag.NET.Abstractions;
using Rag.NET.Api.Contracts;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using ZeroAlloc.Results;

namespace Rag.NET.Api.Client;

/// <summary>
/// An <see cref="IRagPipeline"/> that calls a <c>Rag.NET.Api</c> server over HTTP.
/// </summary>
/// <remarks>
/// <see cref="IngestAsync"/> and <see cref="RetrieveAsync"/> return a server error as a failed
/// result, as the in-process pipeline does (#1260): a 422 is <see cref="RagError.ValidationFailed"/>
/// with the server's failures, a 429 is <see cref="RagError.CallRefused"/>, any other failing status
/// is <see cref="RagError.HttpFailed"/>, and a call that received no response is
/// <see cref="RagError.TransportFailed"/>. The caller's own cancellation still throws. The methods
/// that return no result, <see cref="AskAsync"/>, <see cref="AskStreamingAsync"/> and
/// <see cref="DeleteAsync"/>, throw <see cref="HttpRequestException"/> on a failing status.
/// </remarks>
public sealed class HttpRagPipeline : IRagPipeline
{
    private readonly HttpClient _httpClient;

    public HttpRagPipeline(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<Result<IngestionResult, RagError>> IngestAsync(
        Stream document,
        DocumentMetadata metadata,
        IngestionOptions? options = null,
        IProgress<IngestionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(document, Encoding.UTF8, leaveOpen: true);
        var content = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        var request = new IngestRequest
        {
            Content = content,
            DocumentId = metadata.DocumentId,
            FileName = metadata.FileName,
            ContentType = metadata.ContentType,
            // The REST wire contract still carries tags as strings (ToString is lossless as
            // text but drops the kind); a typed JSON contract is follow-up work tracked with
            // the typed-metadata change.
            Tags = metadata.Tags.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal),
            Options = RagOptionsWire.ToDto(options),
        };

        var sent = await PostAsync<IngestRequest, IngestResponse>("/rag/ingest", request, cancellationToken).ConfigureAwait(false);
        if (!sent.IsSuccess)
            return Result<IngestionResult, RagError>.Failure(sent.Error);

        return Result<IngestionResult, RagError>.Success(new IngestionResult
        {
            DocumentId = new DocumentId(sent.Value.DocumentId),
            ChunksStored = sent.Value.ChunksStored
        });
    }

    public async Task<Result<IReadOnlyList<SearchResult>, RagError>> RetrieveAsync(
        string query,
        RetrievalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new RetrieveRequest { Query = query, Options = RagOptionsWire.ToDto(options) };

        var sent = await PostAsync<RetrieveRequest, RetrieveResponse>("/rag/retrieve", request, cancellationToken).ConfigureAwait(false);
        if (!sent.IsSuccess)
            return Result<IReadOnlyList<SearchResult>, RagError>.Failure(sent.Error);

        return Result<IReadOnlyList<SearchResult>, RagError>.Success(
            sent.Value.Results.Select(MapToSearchResult).ToList());
    }

    // Sends a request whose answer is a Result: a failing status and a missing response become a
    // RagError instead of an exception (#1260). Only the caller's own cancellation throws.
    private async Task<Result<TResponse, RagError>> PostAsync<TRequest, TResponse>(
        string path, TRequest request, CancellationToken cancellationToken)
        where TResponse : class
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync(path, request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return Result<TResponse, RagError>.Failure(ToRagError(response.StatusCode, body, RequestUriFor(path)));
            }

            var value = await response.Content.ReadFromJsonAsync<TResponse>(cancellationToken).ConfigureAwait(false);
            return value is null
                ? Result<TResponse, RagError>.Failure(new RagError.HttpFailed(HttpStatusCode.NoContent, "The server answered with an empty body.")
                {
                    RequestUri = RequestUriFor(path),
                })
                : Result<TResponse, RagError>.Success(value);
        }
        // The response is buffered, so a body that stops arriving is an HttpRequestException too.
        // A timeout is a TaskCanceledException; only the caller's token tells it from a cancel.
        catch (Exception ex) when (ex is HttpRequestException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return Result<TResponse, RagError>.Failure(new RagError.TransportFailed(ex));
        }
    }

    // The URL this client asked for, as RagError.HttpFailed.RequestUri defines it: not the
    // response's RequestMessage, which a handler may leave unset or point past a redirect.
    private Uri RequestUriFor(string path) =>
        _httpClient.BaseAddress is { } baseAddress
            ? new Uri(baseAddress, path)
            : new Uri(path, UriKind.RelativeOrAbsolute);

    // The inverse of the server's MapRagError: 422 and 429 carry a case of their own, and every
    // other failing status stays an HTTP failure with the server's body.
    private static RagError ToRagError(HttpStatusCode status, string body, Uri? requestUri) => status switch
    {
        HttpStatusCode.UnprocessableEntity when ReadValidationFailures(body) is { } failures
            => new RagError.ValidationFailed(failures),
        HttpStatusCode.TooManyRequests => new RagError.CallRefused(new CallRefusedException(
            ReadProblemDetail(body) ?? "The server refused the call.")),
        _ => new RagError.HttpFailed(status, body) { RequestUri = requestUri },
    };

    // The server's 422 body: { "errors": [ { "propertyName": "...", "errorMessage": "..." } ] }.
    private static List<ValidationFailure>? ReadValidationFailures(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("errors", out var errors)
                || errors.ValueKind != JsonValueKind.Array)
                return null;

            var failures = new List<ValidationFailure>();
            foreach (var error in errors.EnumerateArray())
            {
                if (error.ValueKind != JsonValueKind.Object)
                    return null;
                failures.Add(new ValidationFailure(
                    ReadString(error, "propertyName") ?? string.Empty,
                    ReadString(error, "errorMessage") ?? string.Empty));
            }

            return failures;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The detail of the server's problem-details body, such as "Call refused: ...".
    private static string? ReadProblemDetail(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? ReadString(document.RootElement, "detail")
                : null;
        }
        catch (JsonException)
        {
            return string.IsNullOrWhiteSpace(body) ? null : body;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public async Task<RagResponse> AskAsync(
        string query,
        RagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new AskRequest { Query = query, Options = RagOptionsWire.ToDto(options) };

        var response = await _httpClient.PostAsJsonAsync("/rag/ask", request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var askResponse = await response.Content.ReadFromJsonAsync<AskResponse>(cancellationToken).ConfigureAwait(false);
        return new RagResponse
        {
            Answer = askResponse!.Answer,
            Sources = askResponse.Sources.Select(MapToSearchResult).ToList()
        };
    }

    public async IAsyncEnumerable<RagStreamingUpdate> AskStreamingAsync(
        string query,
        RagOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = new AskRequest { Query = query, Options = RagOptionsWire.ToDto(options) };

        using var message = new HttpRequestMessage(HttpMethod.Post, "/rag/ask/stream")
        {
            Content = JsonContent.Create(request),
        };
        using var response = await _httpClient.SendAsync(
            message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                var text = line["data: ".Length..];
                yield return new RagStreamingUpdate { TextDelta = text };
            }
        }
    }

    public async Task DeleteAsync(string documentId, CancellationToken cancellationToken = default)
    {
        var response = await _httpClient.DeleteAsync($"/rag/documents/{documentId}", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static SearchResult MapToSearchResult(SearchResultDto dto) =>
        new()
        {
            Score = dto.Score,
            RelevanceScore = dto.RelevanceScore,
            Chunk = new TextChunk
            {
                Text = dto.Text,
                DocumentId = new DocumentId(dto.DocumentId),
                ChunkIndex = dto.ChunkIndex,
                // The REST wire format carries metadata as strings, so everything read through
                // the HTTP client is String-kind — same as data stored before values had types.
                Metadata = dto.Metadata.ToDictionary(kv => kv.Key, kv => (MetadataValue)kv.Value, StringComparer.Ordinal)
            }
        };
}
