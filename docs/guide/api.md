---
id: api
title: REST and gRPC APIs
sidebar_label: REST and gRPC
sidebar_position: 13
---

# REST and gRPC APIs

`Rag.NET.Api` and `Rag.NET.Api.Grpc` serve a pipeline over the network. Each has a matching
client package — `Rag.NET.Api.Client` and `Rag.NET.Api.Grpc.Client` — that implements
`IRagPipeline` against it, so calling code does not know whether the pipeline is in-process or
three hops away.

That symmetry is the point. A service that takes `IRagPipeline` in its constructor works
unchanged whether you register the real pipeline, the HTTP client, or the gRPC client.

## When you need one

You do not need either for a single application that ingests and queries its own corpus — host
the pipeline in-process and skip this page. Reach for a server when:

- **Several applications share one corpus.** One pipeline owns the vector store and the
  embedding spend; everything else talks to it.
- **The caller is not .NET.** REST and gRPC are the two ways out of the ecosystem.
- **Ingestion and query have different scaling shapes.** Ingestion is bursty and slow, query is
  steady and fast; separating them lets you size them separately.

If the caller is an LLM agent rather than an application, you want the
[MCP server](mcp.mdx) instead — it exposes the same pipeline as tools rather than as endpoints.

## REST

```bash
dotnet add package Rag.NET.Api
```

```csharp
builder.Services.AddRagNet(rag => rag
    .UseQdrant("localhost", 6334, "docs", vectorDimensions: 1536));

builder.Services.AddRagNetApi(o => o.ApiKeys = [builder.Configuration["RagApiKey"]!]);

var app = builder.Build();

app.UseRagNetApiAuthentication();   // must come before MapRagNetApi
app.MapRagNetApi();

app.Run();
```

### Endpoints

| Method | Path | Maps to |
|---|---|---|
| `POST` | `/rag/ingest` | `IngestAsync` |
| `POST` | `/rag/retrieve` | `RetrieveAsync` |
| `POST` | `/rag/ask` | `AskAsync` |
| `POST` | `/rag/ask/stream` | `AskStreamingAsync`, as server-sent events; same body as `/rag/ask` |
| `DELETE` | `/rag/documents/{documentId}` | `DeleteAsync` |

`RagApiOptions.RoutePrefix` changes the `/rag` prefix.

### Request options

`/rag/ask` and `/rag/ask/stream` take a query and an `options` object that mirrors `RagOptions`,
with `retrieval` nested inside it the way `RagOptions.Retrieval` is. `/rag/retrieve` takes an
`options` object that mirrors `RetrievalOptions`, and `/rag/ingest` one that mirrors
`IngestionOptions`, so `overwrite`, the embedding batch settings and the `maxLlmCalls` and
`maxLlmTokens` caps reach the server's pipeline. Every field is optional. One you leave out takes
the value the in-process `RagPipeline` uses when a caller does not set it, so hybrid search is off
unless you turn it on. `timeWeightingHalfLife` is written as `d.hh:mm:ss`, so `"30.00:00:00"` is thirty
days; the gRPC API takes a `google.protobuf.Duration`.

```json
{
  "query": "What changed in the 2026 tax rules?",
  "options": {
    "retrieval": { "topK": 8, "useHybridSearch": true, "useMmr": true },
    "synthesisStrategy": "Refine"
  }
}
```

The same rules as in-process apply, and the server answers `400` with the offending fields named:

- `retrieval` together with any short-form retrieval field, such as `topK`, is rejected.
- The fields that shape the prompt, `systemPrompt`, `temperature`, `conversationHistory` and the
  map-reduce and refine prompt templates, are rejected unless the server opts in with
  `RagApiOptions.AllowClientPromptOverrides`. It is off by default, so a client cannot replace the
  server's prompt unless the server allows it. Retrieval fields are always accepted.

Options the pipeline itself rejects, such as a `topK` of 0 or a `timeWeightingHalfLife` that is not
greater than zero, are a `422` that names them, on the ask endpoints too.

`RetrievalOptions.Filter` is a specification object, code rather than data, so it has no field.
The clients throw `NotSupportedException` when it is set instead of dropping it.

Before 2.0 the requests carried only flat `topK` and `useHybridSearch` fields, hybrid search
defaulted to on, and the stream endpoint was `GET /rag/ask/stream?query=...` with no options.
Clients and servers must be upgraded together.

### Results

`/rag/retrieve` answers with `results` and `/rag/ask` with `answer` and `sources`. Both lists hold the
same objects, in the order the in-process pipeline returns them;
[what that order means](retrieval.md#searchresult) is the same here:

```json
{
  "text": "The warranty covers parts for two years.",
  "documentId": "warranty.md",
  "chunkIndex": 3,
  "score": 0.41,
  "metadata": { "department": "support" },
  "relevanceScore": 0.97
}
```

`relevanceScore` is [the reranker's number](retrieval.md#reading-the-relevance) and `null` when the
result has none, for example without a reranker on the server. A server before this field leaves it
out, and the clients read that as `null` too.

### Authentication is a decision you have to make

`AddRagNetApi` throws if you have not made it. An empty `ApiKeys` with `AllowAnonymous` left
`false` is the shape that serves every endpoint — including ingest and delete — to anyone who
finds the port, so it is rejected at startup rather than at the first unwanted request:

```csharp
// Throws: neither a key nor an explicit opt-out.
builder.Services.AddRagNetApi();

// Throws: the two contradict each other.
builder.Services.AddRagNetApi(o => { o.ApiKeys = ["k"]; o.AllowAnonymous = true; });

// Fine — keys required.
builder.Services.AddRagNetApi(o => o.ApiKeys = ["k1", "k2"]);

// Fine — anonymous, and you said so.
builder.Services.AddRagNetApi(o => o.AllowAnonymous = true);
```

Configuring keys is not enough on its own. `UseRagNetApiAuthentication()` is what puts the
middleware in the pipeline, and omitting it used to leave the keys configured, unread, and every
endpoint open. `MapRagNetApi` now throws when the `Use` call has not run, which is also why the
`Use` call must come first: an `IEndpointRouteBuilder` cannot inspect the middleware pipeline, so
the check is on the marker that `Use` sets.

### Webhooks

`MapRagNetWebhooks()` adds a signed endpoint that parses an inbound payload with the registered
`IWebhookPayloadParser` and enqueues the resulting jobs on the `IIngestionJobQueue` — the
push half of [event-driven ingestion](ingestion.md#event-driven-ingestion), where a SaaS source
tells you a document changed instead of being polled.

```csharp
builder.Services.AddRagNetWebhooks(o => o.Secret = builder.Configuration["WebhookSecret"]!);
app.MapRagNetWebhooks();
```

The route is deliberately exempt from API-key auth: the HMAC signature over the raw body is the
credential, and the sender has no key to present. It answers `202 Accepted` with
`{ enqueued: n }`, `401` on a missing or invalid signature, `400` on invalid JSON or a rejected
payload, and `503` when no `IIngestionJobQueue` is registered.

### The HTTP client

```bash
dotnet add package Rag.NET.Api.Client
```

```csharp
services.AddRagNetApiClient(o =>
{
    o.BaseUrl = "https://rag.internal:5001";
    o.ApiKey  = configuration["RagApiKey"]!;
});
```

This registers an `IRagPipeline`. Inject it exactly as you would the in-process one.

`IngestAsync` and `RetrieveAsync` report a server error the way the in-process pipeline does, as
a failed `Result` rather than an exception
([#1260](https://github.com/MarcelRoozekrans/Rag.NET/issues/1260)). A 422 is
`RagError.ValidationFailed` with the server's failures, a 429 is `RagError.CallRefused`, any other
failing status is `RagError.HttpFailed` with the status, the body and, in `RequestUri`, the URL
the client requested, before any redirect. A call that got no response,
a client timeout included, is `RagError.TransportFailed`. Your own cancellation still throws.
`AskAsync`, `AskStreamingAsync` and `DeleteAsync` return no `Result`, so they throw
`HttpRequestException` on a failing status.

## gRPC

```bash
dotnet add package Rag.NET.Api.Grpc
```

```csharp
builder.Services.AddRagNet(rag => rag.UseQdrant(/* … */));
builder.Services.AddRagNetGrpcApi(o => o.ApiKeys = [builder.Configuration["RagApiKey"]!]);

var app = builder.Build();
app.MapRagNetGrpcApi();
app.Run();
```

`AddRagNetGrpcApi` enforces the same either-keys-or-explicit-anonymous rule as `AddRagNetApi`,
for the same reason. `MapRagNetGrpcApi()` is the mapping call — the service implementation itself
is internal, so there is no `MapGrpcService<T>()` for you to write.

The service contract is five methods, one per pipeline operation:

```proto
service RagService {
  rpc Ingest    (IngestRequest)   returns (IngestResponse);
  rpc Retrieve  (RetrieveRequest) returns (RetrieveResponse);
  rpc Ask       (AskRequest)      returns (AskResponse);
  rpc AskStream (AskRequest)      returns (stream AskStreamUpdate);
  rpc Delete    (DeleteRequest)   returns (DeleteResponse);
}
```

`AskRequest`, `RetrieveRequest` and `IngestRequest` carry the same options as the REST bodies, as
`RagOptionsProto`, `RetrievalOptionsProto` and `IngestionOptionsProto`. Their fields are `optional`, so an unset field takes
the in-process default; the numbers of the removed flat fields are `reserved`. The same requests
are refused, with `INVALID_ARGUMENT` naming the fields, and
`RagGrpcApiOptions.AllowClientPromptOverrides` is the opt-in for the prompt-shaping fields.
Options the pipeline itself rejects, such as a negative `max_llm_calls`, and content no parser
handles are `INVALID_ARGUMENT` too, where REST answers 422 and 400; a refused call is
`RESOURCE_EXHAUSTED`.

In a result, `relevance_score` is `optional` as well: it is unset when the result has
[no relevance](retrieval.md#reading-the-relevance), so check its presence before you read it.

`rag.proto` lives at `src/Rag.NET.Api.Grpc/Protos/rag.proto` in the repository. It is compiled
into the package rather than shipped alongside it, so a non-.NET caller generating its own client
takes the file from source control.

```bash
dotnet add package Rag.NET.Api.Grpc.Client
```

```csharp
services.AddRagNetGrpcClient(o =>
{
    o.BaseUrl = "https://rag.internal:5002";
    o.ApiKey  = configuration["RagApiKey"]!;
});
```

The key travels as call credentials on every request.

As with the HTTP client, `IngestAsync` and `RetrieveAsync` return a failed `Result` instead of
throwing ([#1260](https://github.com/MarcelRoozekrans/Rag.NET/issues/1260)). The service sends a
validation failure's fields in the `rag-validation-failure-bin` trailers, so `INVALID_ARGUMENT`
comes back as `RagError.ValidationFailed` with the same failures. `RESOURCE_EXHAUSTED` is
`RagError.CallRefused`; `UNAVAILABLE`, `DEADLINE_EXCEEDED` and a call that failed before any
response are `RagError.TransportFailed`; any other status is `RagError.HttpFailed` with the HTTP
status that corresponds to it, such as 401 for `UNAUTHENTICATED`. `AskAsync`, `AskStreamingAsync`
and `DeleteAsync` throw `RpcException`.

## Choosing between them

| | REST | gRPC |
|---|---|---|
| Non-.NET callers | Any HTTP client | Needs a generated client from `rag.proto` |
| Streaming answers | Server-sent events over `POST` | A native server-streaming call |
| Payload | JSON | Protobuf — smaller and faster to parse |
| Debugging | `curl`, browser dev tools | `grpcurl`, or a proto-aware proxy |
| Metadata fidelity | Typed JSON | `map<string,string>` — [typed chunk metadata](ingestion.md#typed-metadata-values) is flattened to strings on the wire |

REST unless you have a reason. The metadata row is the one that bites: chunk metadata in a result
arrives as strings over gRPC. A metadata filter in the request options keeps its type on both.

## What neither gives you

Both expose the pipeline, not the corpus. There is no endpoint that lists documents, reports
index size or replays a query's stages — that is [the diagnostics
package](diagnostics.md) and its own opt-in endpoint. And neither carries
[security](security.md) with it: an API key says the caller is allowed to reach the pipeline, not
which chunks they are allowed to see. If chunks are access-controlled, `Rag.NET.Security`'s RBAC
and the `ICallerContext` binding in `Rag.NET.Security.AspNetCore` are what enforce that, and they
are a separate decision from this one.
