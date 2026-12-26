# Telemetry names from the product-line conventions (#1072)

**Date:** 2026-12-25 · **Issue:** #1072 · **Release:** a 3.x minor, with the removals in 4.0.0 ·
**Decisions below made by the operator:** 2026-12-25

## Intent

Another product must be able to read what Rag.NET records. The
[product-line telemetry conventions](https://github.com/MarcelRoozekrans/product-line/blob/main/docs/telemetry.md)
follow the OpenTelemetry GenAI semantic conventions v1.41.0. Nobody who reads the current names may
lose them inside 3.x.

## Decisions the operator made

1. **Convention spans are added as child spans.** Every `ragnet.*` span stays for good. A span has
   one name, so renaming one leaves no overlap. Model calls use the OpenTelemetry clients of
   Microsoft.Extensions.AI, which core then depends on. A client the host already instrumented is
   skipped.
2. **Old attribute names stay until 4.0.0.** Every 3.x release from this one emits the old and the
   prefixed name.
3. **`ragnet.*.duration` switches from milliseconds to seconds in 4.0.0.** The metric names stay, so
   both units cannot be emitted together. The docs announce it in 3.x.
4. **#1346 merges first.** It publishes the source and meter names. They do not change here.

## Findings it rests on

Checked against main at c9244f09.

- `OpenTelemetryChatClient` and `OpenTelemetryEmbeddingGenerator` document v1.41 in 10.11.1, the
  net10.0 pin, and in 11.1.0, the net11.0 pin. They take a source name and record
  `gen_ai.client.operation.duration` and `gen_ai.client.token.usage`. Content capture is off unless
  `OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT` is `true`.
- Core references only `Microsoft.Extensions.AI.Abstractions` today.
- All seven vector store packages open `ragnet.vectorstore.search` themselves.
- `StageActivityListener` in `Rag.NET.Diagnostics` records only spans whose name starts with
  `ragnet.`, so the new spans do not become stages.

## Design

**Retrieval.** Each vector store opens `retrieval {collection}` around its query, inside its
`ragnet.vectorstore.search` span, through `src/Shared/RetrievalSpan.cs`. It sets
`gen_ai.operation.name` to `retrieval` and `gen_ai.data_source.id` to the collection or index name.
Without a known name the span is called `retrieval` and the id is left out. A failed query sets
`error.type` and the span status, but not the message, which can repeat the query or the data. The sparse searches of PgVector, Pinecone and Qdrant open it too,
although they have no `ragnet.vectorstore.search` span. The in-memory store and a store the host
wrote itself emit no such span; the docs show how to add one.

**Model calls.** The registered `IChatClient` and `IEmbeddingGenerator<string, Embedding<float>>`
are decorated with the two clients, on the source name `Rag.NET`, at four points:

- `ServiceDecorationHelper.Decorate` instruments a client before the first `Use*` decorator wraps it.
- `AddRagNet` instruments what nothing decorated, after `configure`.
- A named pipeline instruments the client it inherits from the root, at `Get(name)`.
- `UseFallbackChain` instruments each client of the chain, so each attempt has its own span.

A client the host already instrumented, found through `GetService`, gets no second OpenTelemetry
client. One registered after `AddRagNet`, or handed to an option such as `SummaryChatClient`, is not
decorated; the docs say so.

**Attributes.** One shared helper sets both names. The new name is the old one with `ragnet.` in
front: `ragnet.document.id`, `ragnet.vector.store`, `ragnet.graphrag.entity.count`. The metric tags
`surface`, `direction` and `outcome` follow the same rule. `gen_ai.*` names are untouched. A test
reads the source tree and fails on a tag that is neither prefixed nor from an OpenTelemetry
convention, also when it goes through the helper.

**`gen_ai.*` on `ragnet.ask`.** These attributes belong on the `chat` child span, which carries them
now. They stay on `ragnet.ask` until 4.0.0 under the overlap rule. Until then a query that sums
`gen_ai.usage.*` over all spans counts an answer twice; the docs say to filter on the `chat` span.

## Changed while building, 2026-12-26

- The first version decorated before and after `configure`. For a client registered inside
  `configure` that put the span outside the budget and rate-limit decorators, so a refused call and
  the wait for a permit counted as a model call. The span is now always innermost.
- Named pipelines were missing: they receive the host's client after `AddRagNet` has returned.
- The OpenTelemetry clients dispose what they wrap, and the container disposes what a factory
  returns. A non-owning wrapper keeps both away from a client instance the host owns. It is there
  for an already instrumented client too, so the resolved object is never the registered one; tests
  that compared the two now ask `GetService`.
- `RetrievalSpan` is a file of its own, because only the vector stores need it.

## For 4.0.0, tracked in #1157

- Drop the unprefixed attribute names and metric tags.
- Drop `gen_ai.*` from `ragnet.ask`.
- Record `ragnet.*.duration` in seconds.

## Out of scope

Choosing a backend, and recording prompt text or tool input by default.
