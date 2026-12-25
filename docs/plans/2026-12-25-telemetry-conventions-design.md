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

**Retrieval.** Each vector store opens `retrieval {collection}` inside its
`ragnet.vectorstore.search` span, through a helper in `src/Shared/RagTelemetrySource.cs`. It sets
`gen_ai.operation.name` to `retrieval` and `gen_ai.data_source.id` to the collection or index name.
Without a known name the span is called `retrieval` and the id is left out. A store the host wrote
itself emits no such span; the docs show how to add one.

**Model calls.** `AddRagNet` decorates the registered `IChatClient` and
`IEmbeddingGenerator<string, Embedding<float>>` with the two clients, on the source name `Rag.NET`.
It does so before `configure` runs, so the decorators of `UseCostBudgeting` and `UseCallBudgets` sit
outside it and a refused call has no span. It does so again after `configure`, for a client
registered inside it. Each decorator first asks the inner client for an existing OpenTelemetry client
through `GetService` and returns the inner client unchanged when there is one. A client registered
after `AddRagNet`, or handed to an option such as `SummaryChatClient`, is not decorated; the docs
say so.

**Attributes.** One shared helper sets both names. The new name is the old one with `ragnet.` in
front: `ragnet.document.id`, `ragnet.vector.store`, `ragnet.graphrag.entity.count`. The metric tags
`surface`, `direction` and `outcome` follow the same rule. `gen_ai.*` names are untouched. A test
reads the source tree and fails on a tag that is neither prefixed, nor `gen_ai.*`, nor set through
the helper.

**`gen_ai.*` on `ragnet.ask`.** These attributes belong on the `chat` child span, which carries them
now. They stay on `ragnet.ask` until 4.0.0 under the overlap rule. Until then a query that sums
`gen_ai.usage.*` over all spans counts an answer twice; the docs say to filter on the `chat` span.

## For 4.0.0, tracked in #1157

- Drop the unprefixed attribute names and metric tags.
- Drop `gen_ai.*` from `ragnet.ask`.
- Record `ragnet.*.duration` in seconds.

## Out of scope

Choosing a backend, and recording prompt text or tool input by default.
