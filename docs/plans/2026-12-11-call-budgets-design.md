# Per-operation LLM call budgets (#1106)

**Date:** 2026-12-11 · **Issue:** #1106 · **Release:** a 3.x minor ·
**Approved by the operator:** 2026-12-11

## Intent

`UseCostBudgeting` caps money per day or month. Nothing caps one operation: with defaults, HyDE
under multi-query makes 13 chat calls for one search, and RAPTOR, GraphRAG and metadata extraction
make calls per cluster or per chunk, so one large document can spend the day's budget. For a local
model, where money means nothing and time is the constraint, there is no cap at all. This step
adds a call and token budget per query and per document. When the budget is spent, the next chat
call is refused and the operation degrades: it does not fail. Nothing public is removed or changed;
breaking changes wait for 4.0.

## Decisions the operator made on 2026-12-11

1. **A spent call budget is a refusal that allows degradation.** A new
   `CallBudgetExhaustedException` derives from `CallRefusedException`, and `CallRefusedException`
   gains a virtual `AllowsDegradation`, `false` by default and `true` on the new type. The catch
   sites that degrade on a model failure stop rethrowing a refusal that allows degradation. The
   money budget's `BudgetExceededException` keeps failing the operation, as #938 and #948 decided.
   The refusal is still a refusal: at the top it is reported as `RagError.CallRefused`, never as
   `ModelCallFailed`, because no model was called.
2. **The answer call does not count.** `MaxCallsPerQuery` covers retrieval: HyDE, multi-query,
   self-query, adaptive and corrective retrieval, reranking and compression that call a model.
   `AskAsync`'s answer generation runs in a separate scope with no cap, so HyDE cannot starve the
   answer.
3. **In scope:** calls per query and per document, tokens per query and per document, nesting,
   span telemetry, strict mode, and per-call overrides on `RetrievalOptions` and
   `IngestionOptions`.

## Findings it rests on

Checked against main at 4a87d6fa.

- `CallRefusedException`, `src/Rag.NET.Abstractions/Models/CallRefusedException.cs`, is a public,
  non-sealed class. `BudgetExceededException` is its only subtype in `src/`. Adding a virtual
  property to it is additive.
- 53 `catch (CallRefusedException) { throw; }` sites in 40 files sit before a broader catch; none
  has a `when` filter. Three kinds matter. 40 are **degrading** sites, which swallow a model failure
  and continue with a fallback: HyDE uses the raw query, multi-query runs the original query only,
  reranking returns the unreranked results, metadata extraction skips, the LLM sanitisers fall back
  to regex. 10 are **translating** sites, which wrap the failure into `ModelCallException` or
  `VisionDescriptionException` and throw: `EmbeddingBehavior`, `SemanticChunkingStrategy`, the
  vision parsers, RAPTOR's summary and summary embedding, and GraphRAG's community report, report
  embedding and entity embedding. The rest are **entry points** mapping to `RagError.CallRefused`:
  `PipelineIngestor`, `PipelineRetriever`, `DeepResearchRetriever` and `TagRetriever`.
- Some chat calls have no refusal catch, so a refusal propagates bare. `SelfQueryBehavior.ParseAsync`
  catches only `JsonException`, which it degrades by turning self-query off. GraphRAG's entity
  extraction chat call, global search and `GraphRagSearch` have no fallback at all.
- `DeepResearchRetriever` returns a sub-query's `RagError.CallRefused` result instead of skipping
  it, `src/Rag.NET/Retrieval/DeepResearchRetriever.cs:98`, and rethrows a refusal at :109.
- `ModelFailureHandling.Skip` exists only on `RaptorOptions.OnModelFailure` (#1103). RAPTOR's skip
  catches `ModelCallException` only.
- `CostTrackingChatClient` enforces the money budget before each call and records usage after it,
  from `ChatResponse.Usage` or a cl100k estimate through the internal `CostAccounting`.
- The query span `ragnet.query` is opened by `RagPipeline.RetrieveAsync`, `AskAsync` and
  `AskStreamingAsync`; `PipelineRetriever` opens `ragnet.retrieve`, and `DeepResearchRetriever`
  calls the inner retriever once per sub-question. `PipelineIngestor` opens `ragnet.ingest` per
  document, and `IngestFromProviderAsync` calls it per entry.
- `RagOptions.Retrieval` carries a whole `RetrievalOptions` into `AskAsync`, so a per-call
  override on `RetrievalOptions` reaches `AskAsync` with no change to `RagOptions`.

## Design

### The ambient scope

`LlmCallScope`, public, in `Rag.NET.Abstractions`, held in an `AsyncLocal`. Hosts can open their
own scopes, as CoResearcher does per paper and per ingest step.

- `LlmCallScope.Current` is the innermost open scope, or `null`.
- `BeginQuery(maxCalls, maxTokens)` and `BeginDocument(maxCalls, maxTokens)` open a capped scope,
  and `BeginUncapped()` opens one with no cap. A cap left `null` is unlimited.
- **Joining.** `BeginQuery` inside an open query scope joins it and returns a handle whose
  `Dispose` does nothing. So `DeepResearchRetriever`'s sub-retrievals share the caller's budget,
  and a host scope around `RetrieveAsync` is the one that counts. A document scope inside a query
  scope, or a query scope inside a document scope, opens a new scope: an ingest that runs a
  retrieval does not share the retrieval's budget. `BeginDocument` always opens a new scope, so
  each document starts fresh.
- `Dispose` restores the parent. A scope tracks `CallsSpent` and `TokensSpent`.
- **Reservation.** A call reserves its slot with an atomic compare-and-increment before it runs,
  so concurrent calls, such as multi-query's parallel HyDE, never exceed `MaxCalls`. The token cap
  is checked before the call against the tokens recorded so far, so a scope can go over it by at
  most the calls already in flight.

### The decorator

`UseCallBudgets(Action<CallBudgetOptions>)` in `Rag.NET` decorates the registered `IChatClient`
with `CallBudgetChatClient`, following `UseCostBudgeting`'s conventions: idempotent, first wins,
and the chat surface is claimed through `CompositionClaims` so a client registered afterwards fails
at resolution instead of running unbudgeted. It works with or without `UseCostBudgeting`, so it
covers local models.

```csharp
rag.UseCallBudgets(b =>
{
    b.MaxCallsPerQuery = 3;
    b.MaxCallsPerDocument = 12;
    b.MaxTokensPerDocument = 200_000;
    b.Strict = true;
});
```

Before each call, `GetResponseAsync` or `GetStreamingResponseAsync`:

- No current scope: with `Strict` the call is refused with `UnbudgetedCallException`, a
  `CallRefusedException` that does not allow degradation, naming the fix. Without `Strict` the call
  runs uncounted.
- A capped scope that is spent: the call is refused with `CallBudgetExhaustedException`, carrying
  the scope kind, which cap was hit, the limit and the amount spent.
- Otherwise the call runs. Its tokens are recorded after it, from `ChatResponse.Usage` or the
  estimate, as `CostTrackingChatClient` does. A stream counts as one call and records its tokens
  when it completes.

Embedding calls are not counted: the issue is about chat fan-out, and embedding is per chunk by
design. Each call through the decorator counts once: retries and fallbacks registered before
`UseCallBudgets` sit inside it and spend one call between them, and a retry registered after it
spends a call per attempt; this is documented. Resilience decorators already treat any
`CallRefusedException` as non-transient, so a refusal is never retried or handed to a fallback
provider.

### Who opens scopes

Scopes are always opened; the caps come from the decorator. A scope carries its kind and any
per-call override; `CallBudgetChatClient` resolves the cap as the scope's override, else the
registered default for its kind. So a package that opens a scope does not need the options, and
without `UseCallBudgets` an open scope costs one `AsyncLocal` write and enforces nothing.

- **Query**, joining an open query scope: `RagPipeline.RetrieveAsync`, and `AskAsync` and
  `AskStreamingAsync` around retrieval; `PipelineRetriever.RetrieveAsync`; `DeepResearchRetriever`,
  which calls the model after its inner retriever, and is reached without `RagPipeline` through the
  Mediator's `RetrieveQueryHandler`. A negative per-call cap is left out of the scope these open,
  and `PipelineRetriever`'s validation rejects the call before any model is called.
- **Answer**: `AskAsync` and `AskStreamingAsync` run the answer engine in a new uncapped scope,
  never joined. A retrieval the engine makes, as FLARE does, opens its own query scope.
- **Document**, always new: `PipelineIngestor.IngestAsync`, per document.
- **Uncapped**, joining any open scope so it never lifts a cap: the entry points that call a chat
  model outside a query or a document. They are `RaptorTreeRebuilder.RebuildAsync`,
  `GraphProjectionRebuilder.RebuildAsync` and `MindMapExtractor.ExtractAsync`. Also
  `ConversationMemoryPipeline.ProcessAsync`, and each answer engine's `AskAsync`, plus
  `ChatAnswerEngine.AskStreamingAsync`; the other engines' streams delegate to `AskAsync`. Also
  `GraphRagSearch.LocalSearchAsync`, whose chat call is the answer, and
  `QuerySanitiserPipelineDecorator`, which sanitises the query before `RagPipeline` is reached.
  And evaluation, whose chat calls all go through `EvaluationChatCaller.CompleteAsync` or
  `LlmJudgeEvaluator.EvaluateAsync`. So `Strict` refuses only calls made outside Rag.NET
  operations, which is what it is for.
- **Streams.** An async iterator's ambient state does not survive a `yield`, so a stream runs
  through an internal helper that re-enters its scope around every step.

Per-call overrides: `RetrievalOptions.MaxLlmCalls` and `MaxLlmTokens`, and the same two on
`IngestionOptions`, replace the registered defaults for that call; `AskAsync` takes them through
`RagOptions.Retrieval`. Set without `UseCallBudgets`, nothing would enforce them, so the call fails
validation with a message naming `UseCallBudgets`.

### Degrading on exhaustion

- **38 of the 40 degrading sites** change `catch (CallRefusedException) { throw; }` to
  `catch (CallRefusedException ex) when (!ex.AllowsDegradation) { throw; }`, so a refusal that
  allows degradation reaches the fallback the site already has. A shared helper is not worth it:
  the filter is the whole change. The other two keep rethrowing every refusal: the sparse writes
  of `ReindexStaleAsync` and `RaptorTreeRebuilder`, where a refusal keeps the old state so a later
  run retries it (#938, #1229), and which call no chat model anyway.
- **`SelfQueryBehavior`** also degrades on it, as it does on unreadable JSON: self-query turns off
  for the request.
- **`DeepResearchRetriever`** skips a sub-query whose refusal allows degradation, as it skips a
  failed one, and still returns any other refusal.
- **The translating sites** keep rethrowing every refusal untouched. A spent budget is not a model
  failure, and wrapping it would report one.
- **`ModelFailureHandling.Skip`** also catches a refusal that allows degradation, so RAPTOR with
  `OnModelFailure = Skip` keeps the leaves.
- **A step with no fallback fails the document or the query** with `RagError.CallRefused`: a
  vision parser, semantic chunking, RAPTOR with the default `Throw`, and GraphRAG extraction,
  community reports and search. Giving GraphRAG a skip mode is #1108's cost-control proposal, and
  stays there. The guide says which steps degrade and which fail.

### Telemetry

When an entry point closes its scope it tags its span: `llm.calls`, `llm.calls.limit`,
`llm.tokens` and `llm.tokens.limit`, the limits only when set. `ragnet.query` and `ragnet.ingest`
carry them, and `Rag.NET.Diagnostics` shows span tags in its traces. A refused call logs a warning
with the scope kind and the cap.

## Testing

Failing tests first, then the change:

- `MaxCallsPerQuery = 1` with HyDE and multi-query on: one chat call, and the search returns
  results.
- A document's ingest stops calling at `MaxCallsPerDocument`; the next document starts fresh.
- An ingest that runs a retrieval: the retrieval has its own budget.
- `DeepResearchRetriever` sub-retrievals share the caller's budget.
- The answer call runs after retrieval spent the budget.
- Concurrent calls in one scope never exceed `MaxCalls`.
- Token caps, from reported usage and from the estimate, and on a stream.
- `Strict` refuses an unscoped call and lets scoped and uncapped calls through.
- Per-call overrides replace the defaults, and fail validation without `UseCallBudgets`.
- The money budget still fails a query and a document.
- Every degrading site degrades on `CallBudgetExhaustedException` and still fails on
  `BudgetExceededException`; every translating site propagates both untouched.
- RAPTOR with `OnModelFailure = Skip` keeps the leaves on exhaustion.
- Span tags are set.

## Out of scope

- Embedding call budgets.
- Budgets that span processes, or a shared budget across documents of one provider run.
