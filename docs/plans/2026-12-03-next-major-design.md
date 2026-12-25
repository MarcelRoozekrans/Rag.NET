# The next major: build every change without breaking, then switch over at once

**Date:** 2026-12-03 · **Issues:** #1102, #1068, #888, #1082, tracked by #1157 · **Release:** 4.0.0

## Intent

#1102 needs breaking changes, and other items in the tracker do too. The operator chose, on
2026-12-03, not to release a major for one of them. Each change ships first in a form that breaks
nobody, in the 3.x minors. Each breaking switch-over is listed here. One major release then makes
all of them together. The milestone **4.0.0** tracks the switch-overs, and none of them may stay
only in this file.

A 3.x step must make its switch-over easy to see coming: the new member exists, the old behaviour
logs a warning or carries `[Obsolete]`, and the docs name the 4.0 behaviour.

## Switch-overs in 4.0.0

| Item | 3.x step, non-breaking | 4.0 switch-over |
|------|------------------------|-----------------|
| #1102 delegate order | `RagBuilder.ConfigureIngestionPipeline` and `ConfigureRetrievalPipeline`, run last | `AddRagNet`'s `ingestion:` and `retrieval:` delegates run last too |
| #1102 strict anchors | A missing anchor, or `after:` and `before:` together, logs a warning on the next build | `Add`, `Move` and `Replace` throw `InvalidOperationException`, or `ArgumentException` for both anchors |
| #1102 moving a placed behaviour | `Move<T>(after:, before:)`. A warning naming `Move` for each add the 4.0 rule will reject: an `Add` or `AddFirst` from a hook or an `AddRagNet` delegate of a behaviour already in the chain, and a `Use*` call's `Add` or `AddFirst` of a behaviour the `ingestion:` or `retrieval:` delegate placed | Host code, meaning the `AddRagNet` delegates and the hooks, throws on an `Add` or `AddFirst` of a behaviour already in the chain, naming `Move`. A `Use*` call's add of a behaviour another `Use*` call placed stays idempotent: layered composition roots reach the same `Use*` call twice. A `Use*` call made inside a hook counts as the hook's own code |
| #1068 deny-by-default | `Untagged = UntaggedChunks.Deny` on `RbacOptions` and `TrustLevelGuardOptions`, and a startup count that warns while `Untagged` is unset or `Deny` | An unset `Untagged` denies: RBAC returns an untagged chunk to no caller, the trust-level guard treats it as `untrusted`. An explicit `Allow` opts out. The startup warning for an unset `Untagged` changes from "4.0 will deny" to "denied" |
| Obsolete forwarders | Already `[Obsolete]` | Delete `SettlePolicy.For` and the one-argument `GraphChunkRoutingBehavior` constructor |
| ZeroAlloc.Rest 4 | #1298: each REST connector has its own JSON context and builds its client itself, still on 1.3.4 | Branch `feat/zeroalloc-rest-4`. The generated clients, such as `JiraApiClient`, and `GeneratedRestClientExtensions` become internal in the eleven connectors. The eight REST data providers yield `RagError.TransportFailed` for a refused connection, a timeout or an open circuit, where the exception escapes in 3.x; the operator chose that on 2026-12-25 |
| #1082 compatibility files | None | Delete `CompatibilitySuppressions.1.x.xml` in `Rag.NET.Api` and `Rag.NET.Api.Grpc`, and `2.x` in `Rag.NET.GraphRag`, once `pack-validate` warns about them |

#888, the query or document role on embedding calls, is additive through
`EmbeddingGenerationOptions.AdditionalProperties` and ships in a minor. It joins this list only if
its design changes an interface.

The old telemetry names from #1072 are not part of 4.0.0. #1072 keeps them for at least one minor
after the new names ship, and has not started.

## #1102 in 3.x

What happens today: `AddRagNet` runs the `ingestion:` and `retrieval:` delegates before
`configure`, so they cannot see a behaviour that `UseRaptor`, `UseGraphRag`,
`UseMindMapExtraction`, `UseContextualCompressionInRetrieval`, diagnostics or security add. `Add`
with an anchor that is missing appends innermost, `Replace` of a missing type does nothing, and
`after:` wins silently over `before:`.

- **`RagBuilder.ConfigureIngestionPipeline(Action<IngestionPipelineBuilder>)`** and
  **`ConfigureRetrievalPipeline(Action<RetrievalPipelineBuilder>)`**. `AddRagNet` runs them after
  `configure` and after the `Wire*` steps, in the order they were registered. They see the final
  chain. A hook registered after `AddRagNet` returned runs at once. Hooks run during
  registration, never inside `Build`, and `Build` holds no lock while it resolves behaviours: three
  review rounds on #1158 each found a lock-order deadlock in a design that ran hooks or resolved
  behaviours under a lock. A hook registered after `AddRagNet` returned throws out of the
  `Configure*Pipeline` call that registered it. A hook registered inside `configure` runs later,
  so its exception comes out of `AddRagNet`, and a `try` around its `Configure*Pipeline` call
  inside `configure` cannot catch it.
- **`Move<T>(after:, before:)`** places a behaviour that is already in the chain. A behaviour not
  in the chain is inserted, as `Add` would. This is how a host overrides a `Use*` default from a
  hook; `Add` stays idempotent, so it cannot.
- **`TryAdd<T>(after:, before:)`** and **`TryReplace<TOld, TNew>()`** do nothing when the anchor
  or the old type is missing. They are for an anchor the caller knows may be absent, and do not
  warn about one. `TryAdd` without an anchor inserts as `Add` does. For a behaviour already in the
  chain `TryAdd` does nothing and stays silent, in 3.x and from 4.0: it adds only what is absent,
  where `Add` from host code warns and later throws.
- **Warnings.** `Add` of a behaviour not yet in the chain and `Move` record a missing anchor;
  `Add` of a behaviour already in the chain returns before it looks at the anchor. `Replace`
  records a missing replaced type, and every method records `after:` with `before:`. A `Use*`
  call's `Add` of a behaviour that `AddRagNet`'s delegate placed is recorded too: that is the
  override the guides taught, and the one 4.0 turns into a throw. `Build` logs each one once through the container's `ILoggerFactory`,
  naming the behaviour, the anchor and the 4.0 behaviour. The chain is built as today.
- **Docs.** `docs/guide/architecture.md` shows the full default chains, outermost first, as
  `GetBehaviorTypes()` returns them; today it misses seven behaviours and calls behaviours optional
  that are always listed. It names the behaviours that re-select results, MMR, redundancy
  filtering, reranking and parent-document retrieval, and says a behaviour that makes the final
  cut sits outside all of them. `raptor.md` and `graphrag.md` teach the hooks and `Move` for
  custom positions, and say the delegates run last from 4.0.

Acceptance, from the issue: with `UseRaptor` in `configure`, a hook that calls
`Replace<RaptorIngestionBehavior, MyRaptor>()` ends with `MyRaptor` in the chain, and
`Replace<NotPresent, X>()` logs a warning in 3.x and throws in 4.0.

## Tests

- The issue's acceptance case through the hook, for ingestion and retrieval.
- Hooks run after `configure` and after `Wire*`, in registration order.
- `Move` on a placed and an unplaced behaviour; `TryAdd` and `TryReplace` with a missing anchor
  change nothing and log nothing.
- One warning per missing anchor, missing replaced type and double anchor, logged on the first
  build, and none for a chain without them.
- A default `AddRagNet` logs nothing. Each existing `Use*` placement test already proves its
  anchor is found: a missed anchor would put the behaviour innermost, not next to the anchor.
