using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Grpc.Core;
using Rag.NET.Abstractions;
using Rag.NET.Api.Grpc.Proto;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Remote;
using ZeroAlloc.Results;

namespace Rag.NET.Api.Grpc.Client;

/// <summary>
/// An <see cref="IRagPipeline"/> that calls a <c>Rag.NET.Api.Grpc</c> service.
/// </summary>
/// <remarks>
/// <see cref="IngestAsync"/> and <see cref="RetrieveAsync"/> return a server error as a failed
/// result, as the in-process pipeline does (#1260): <c>INVALID_ARGUMENT</c> carrying validation
/// failures is <see cref="RagError.ValidationFailed"/>, <c>RESOURCE_EXHAUSTED</c> is
/// <see cref="RagError.CallRefused"/>, <c>UNAVAILABLE</c>, <c>DEADLINE_EXCEEDED</c> and a call
/// that failed on the client before any response are <see cref="RagError.TransportFailed"/>, and any other status is <see cref="RagError.HttpFailed"/>
/// with the HTTP status that corresponds to it. The caller's own cancellation still throws. The
/// methods that return no result, <see cref="AskAsync"/>, <see cref="AskStreamingAsync"/> and
/// <see cref="DeleteAsync"/>, throw <see cref="RpcException"/>.
/// </remarks>
public sealed class GrpcRagPipeline(RagService.RagServiceClient grpcClient) : IRagPipeline
{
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
            ContentType = metadata.ContentType ?? string.Empty,
            Options = ProtoOptionsWire.ToProto(options),
        };

        // The gRPC wire format still carries tags as strings (ToString is lossless as text but
        // drops the kind); a typed proto map is follow-up work tracked with the typed-metadata
        // change.
        foreach (var (k, v) in metadata.Tags)
            request.Tags[k] = v.ToString();

        IngestResponse response;
        try
        {
            response = await grpcClient.IngestAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<IngestionResult, RagError>.Failure(ToRagError(ex));
        }
        // A channel with ThrowOperationCanceledOnCancellation throws this for a passed deadline.
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<IngestionResult, RagError>.Failure(new RagError.TransportFailed(ex));
        }

        return Result<IngestionResult, RagError>.Success(new IngestionResult
        {
            DocumentId = new DocumentId(response.DocumentId),
            ChunksStored = response.ChunksStored
        });
    }

    public async Task<Result<IReadOnlyList<SearchResult>, RagError>> RetrieveAsync(
        string query,
        RetrievalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new RetrieveRequest { Query = query, Options = ProtoOptionsWire.ToProto(options) };

        RetrieveResponse response;
        try
        {
            response = await grpcClient.RetrieveAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<IReadOnlyList<SearchResult>, RagError>.Failure(ToRagError(ex));
        }
        // A channel with ThrowOperationCanceledOnCancellation throws this for a passed deadline.
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<IReadOnlyList<SearchResult>, RagError>.Failure(new RagError.TransportFailed(ex));
        }

        return Result<IReadOnlyList<SearchResult>, RagError>.Success(
            response.Results.Select(ToSearchResult).ToList());
    }

    public async Task<RagResponse> AskAsync(
        string query,
        RagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new AskRequest { Query = query, Options = ProtoOptionsWire.ToProto(options) };

        var response = await grpcClient.AskAsync(request, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new RagResponse
        {
            Answer = response.Answer,
            Sources = response.Sources.Select(ToSearchResult).ToList()
        };
    }

    public async IAsyncEnumerable<RagStreamingUpdate> AskStreamingAsync(
        string query,
        RagOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = new AskRequest { Query = query, Options = ProtoOptionsWire.ToProto(options) };

        using var call = grpcClient.AskStream(request, cancellationToken: cancellationToken);

        while (await call.ResponseStream.MoveNext(cancellationToken).ConfigureAwait(false))
        {
            yield return new RagStreamingUpdate { TextDelta = call.ResponseStream.Current.TextDelta };
        }
    }

    public async Task DeleteAsync(string documentId, CancellationToken cancellationToken = default)
    {
        await grpcClient.DeleteAsync(
            new DeleteRequest { DocumentId = documentId },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // The inverse of the service's ToStatusCode (#1260).
    private static RagError ToRagError(RpcException ex) => ex.StatusCode switch
    {
        StatusCode.InvalidArgument when GrpcValidationTrailers.Read(ex.Trailers) is { } failures
            => new RagError.ValidationFailed(failures),
        StatusCode.ResourceExhausted => new RagError.CallRefused(new CallRefusedException(
            string.IsNullOrEmpty(ex.Status.Detail) ? "The server refused the call." : ex.Status.Detail, ex)),
        // No answer from the service: the connection failed, or the call's deadline passed.
        StatusCode.Unavailable or StatusCode.DeadlineExceeded => new RagError.TransportFailed(ex),
        // grpc-dotnet reports a send that failed on the client as Internal, the cause attached.
        _ when ex.Status.DebugException is HttpRequestException or IOException => new RagError.TransportFailed(ex),
        _ => new RagError.HttpFailed(ToHttpStatus(ex.StatusCode), ex.Status.Detail),
    };

    // The usual gRPC-to-HTTP correspondence, as grpc-gateway applies it. A gRPC response is always
    // HTTP 200 on the wire, so this is the library's classification, as RagError.HttpFailed allows.
    private static HttpStatusCode ToHttpStatus(StatusCode code) => code switch
    {
        StatusCode.InvalidArgument or StatusCode.FailedPrecondition or StatusCode.OutOfRange => HttpStatusCode.BadRequest,
        StatusCode.Unauthenticated => HttpStatusCode.Unauthorized,
        StatusCode.PermissionDenied => HttpStatusCode.Forbidden,
        StatusCode.NotFound => HttpStatusCode.NotFound,
        StatusCode.AlreadyExists or StatusCode.Aborted => HttpStatusCode.Conflict,
        StatusCode.Cancelled => (HttpStatusCode)499,
        StatusCode.Unimplemented => HttpStatusCode.NotImplemented,
        _ => HttpStatusCode.InternalServerError,
    };

    private static SearchResult ToSearchResult(SearchResultProto proto)
    {
        var chunk = new TextChunk
        {
            Text = proto.Text,
            DocumentId = new DocumentId(proto.DocumentId),
            ChunkIndex = proto.ChunkIndex
        };

        foreach (var (k, v) in proto.Metadata)
            chunk.Metadata[k] = v;

        return new SearchResult
        {
            Chunk = chunk,
            Score = proto.Score,
            RelevanceScore = proto.HasRelevanceScore ? proto.RelevanceScore : null,
        };
    }
}
