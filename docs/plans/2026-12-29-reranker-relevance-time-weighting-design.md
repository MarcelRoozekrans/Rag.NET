# The reranker's relevance on results, and time weighting that keeps its order (#1105)

**Date:** 2026-12-29 · **Issue:** #1105, building on #1102 · **Release:** 3.x minors ·
**Approved by the operator:** 2026-12-29

## Intent

A reranker decides the order of the results, and then its verdict is lost: the caller cannot see the
relevance score, and later steps sort the list again by the store's score. This work puts the
relevance on each result, makes the later steps keep the order they are given, and adds time
weighting that works on rank, so it composes with any reranker. Existing time weighting keeps its
behaviour in 3.x.

## Findings it rests on

Checked against main at 25bc150f. The issue was written against 2.0.1.

| Claim of the issue | On main |
|---|---|
| Reranking orders by `RelevanceScore` and drops it | True, `RerankingBehavior.cs:28` |
| Time weighting re-sorts by the decayed store score | True, `TimeWeightedRetriever.cs:57`. Reproduced: with `DecayRate = 0`, no decay at all, the reranker's order still becomes the store's |
| It sees only the final `TopK` | True. Reproduced: a fresh result the reranker puts just outside `TopK` cannot come in |
| One rate per hour, no choice per request | True. `RetrievalOptions` has only the on/off flag `UseTimeWeighting` |
| Placement depends on #1102 | Done: the chain has a documented order, `Move` and strict anchors |

What the issue does not name:

- **Parent-document retrieval undoes the reranker too, without time weighting.** It runs outside
  reranking and sorts by `Score`, `ParentDocumentRetrievalBehavior.cs:62`. Reproduced. It also takes the
  best child per parent by the store's score, so the reranker does not decide that either.
- **FLARE does the same.** `FlareAnswerEngine.MergeSources` sorts the sources by `Score` after a
  lookahead. Deep research does not: it fuses by rank.
- **Rank fusion drops `CompressedText`.** `RrfMerger.MergeMany` builds new results from the chunk
  alone, so a deep-research answer with sub-queries loses the compression that
  `UseContextualCompressionInRetrieval` made. Reproduced. A new score would get lost the same way.
- **MMR ignores the order it receives.** It selects by embedding similarity, so with MMR on the
  reranker decides only which candidates MMR sees. The issue asks for time weighting both "just
  outside reranking" and "outside the re-selecting steps (MMR, reranking)". Those differ: only the
  second survives MMR.
- **The post-retrieval guide has the order wrong.** It says redundancy filter, MMR, reranking. The
  chain runs reranking first, then parent documents, the redundancy filter and MMR.
- Both shipped rerankers return a relevance between 0 and 1. A custom `IReranker` may return any
  number, negative ones included. Multiplying a negative score by a decay would raise old results.

Open pull requests: #1345 adds `DocumentCapBehavior` directly outside `MmrBehavior`, a new option, the
proto field 30 and a part of the result cache key. It touches the same files, and no behaviour of it
conflicts. #1344 changes how MMR and the redundancy filter get their embeddings; only
`post-retrieval.md` overlaps. Neither is touched here. This work takes proto field 31, so both can merge
in either order.

## Decisions

Decisions 1 to 4 were put to the operator with options and chosen on 2026-12-29. The rest were
approved with this record.

1. **A new property holds the relevance.** `SearchResult.RelevanceScore`, a `double?`, is set by
   `RerankingBehavior` and is null when no reranker scored the result. `Score` stays the score of the
   search that found the chunk, in 3.x and in 4.0.0. Rejected: overwriting `Score`, now or in 4.0.0, which
   changes its scale for every caller with a threshold; and a metadata key, which writes a per-query value into
   the chunk that the in-memory store also holds, and is untyped.

2. **Rank-based time weighting is a mode of the existing feature.** `TimeWeightedOptions.Mode` is
   `Score`, today's behaviour, or `Rank`. Unset means `Score` in 3.x, with one log line that names the
   option when `UseTimeWeighting` is registered. 4.0.0 makes `Rank` the default, added to #1157.
   Rejected: `Rank` as an opt-in for good, and a separate feature with its own `Use*` call.

3. **It runs outside every step that re-selects.** A new default step, `TimeWeightingBehavior`, sits
   directly outside `MmrBehavior` and inside `ContextBudgetBehavior`. It therefore also holds with MMR
   and parent documents on. Rejected: directly outside `RerankingBehavior`, where MMR overrules it.

4. **`RankK` is 10 by default.** The weight is `decay(age) / (RankK + rank)`. One half-life of age
   moves the first result behind the fresh ones down to about rank `RankK + 2`. With 60, the constant of rank
   fusion, that is past every pool of 15, so any result one half-life older falls below the whole
   pool, and relevance hardly counts. With 10, the first result stays in a top 5 of fresh
   competitors until it is about half a half-life older. The value is reasoned, not measured.

5. **The per-call option is a half-life.** `RetrievalOptions.TimeWeightingHalfLife`, a `TimeSpan?` that
   must be positive, turns rank-based weighting on for one call. It needs no `UseTimeWeighting`, and
   replaces the registered rate and mode for that call. `UseTimeWeighting = false` still turns
   everything off.

6. **`TimeWeightedOptions.HalfLife`** is a positive `TimeSpan?` for both modes. When set it replaces
   `DecayRate`. `DecayRate` stays.

7. **The pool.** The step asks for `MmrCandidateCount` results with MMR on and `CandidateCount`
   otherwise, each `TopK * 3` by default and never less than `TopK`, and tells the next selecting step to
   fetch exactly that. A reranker therefore scores as many candidates as without time weighting.
   Without a reranker or MMR the search returns more candidates than `TopK`, and corrective RAG, which
   makes one chat call per result, makes more calls. The guide says so.

8. **Ages count from the newest dated result in the pool,** not from now. The order is the same,
   because the decay is exponential, and a pool of only old documents no longer rounds to zero. The
   order then does not depend on the time of the query, so a cached result does not go out of date. A
   timestamp in the future counts as now, as today.

9. **An undated result gets the mean decay of the dated ones in the pool.** With no dated result the
   order does not change. `Score` mode keeps its factor of 1. Equal weights keep the incoming order.

10. **The list order is the ranking.** Rank mode changes neither `Score` nor `RelevanceScore`. The steps
    that sort by `Score` after reranking change accordingly:
    - Parent-document retrieval keeps the incoming order, takes the first child of each parent as its
      best, and passes on that child's scores.
    - FLARE merges by rank: each source takes its best place in either list, and the existing context
      wins a tie. A duplicate keeps the instance with the higher `Score`, as today.
    - Rank fusion keeps the result it found first, with only `Score` replaced. After deep research
      with sub-queries, `RelevanceScore` is set to null, because the values belong to different queries.

11. **Every surface carries the relevance.** REST and gRPC responses, both clients, `TraceChunk` and
    `AuditChunkRef` get an optional field. The REST record gets a property, not a constructor
    parameter, so nothing breaks. The new option goes through REST and gRPC, and joins the result
    cache key only when set, so existing entries stay valid.

12. **A relevance that is not a finite number is left null.** A custom reranker may use negative infinity
    to reject a result. The order still follows it, and the result cache cannot store it.

13. **The registered options are not in the cache key.** `Mode`, `RankK` and the registered half-life
    change what the step inside the result cache returns. With a shared cache, two hosts that differ in
    them would read each other's order, so the key gets them while rank mode is active for the call.

## Not in this work

- **MMR that weighs the reranker's relevance** instead of its own similarity. That changes MMR's
  results for everyone and needs a measurement first. The guide will name the current behaviour.
- **`IScoreScaleAware` for rerankers.** Nothing would read it. The property's documentation says that
  the scale is the reranker's own.
- **A threshold on the relevance.**
- **Measuring the effect on answer quality.** The benchmark corpora carry no dates.

## Acceptance criteria of the issue

| Criterion | Met by |
|---|---|
| A very long half-life leaves the reranker's order unchanged | Decisions 2, 8 and 10 |
| A recent result just outside `TopK` can come in | Decisions 3, 4 and 7 |
| An undated document is neither boosted nor penalised | Decision 9 |

## Build order

Each step is one pull request with its failing tests first.

1. `fix`: parent-document retrieval and FLARE keep the order they are given, and rank fusion keeps
   `CompressedText`. The guides get the real execution order.
2. `feat`: `SearchResult.RelevanceScore` on every surface.
3. `feat`: rank-based time weighting, the half-lives and the per-call option. This closes #1105.

## Tests to write first

- Parent-document retrieval after a reranker that reverses the store's order keeps the reranker's
  order, and its choice of child per parent. Without a reranker the results stay as they were.
- FLARE keeps the order of a reranked context and a reranked lookahead.
- Deep research with sub-queries keeps `CompressedText`.
- A reranked result carries the relevance and its own `Score`. After a failed rerank, and with
  reranking off, the relevance is null. Negative infinity becomes null and still sorts last.
- The relevance survives parent documents, both caches, REST and gRPC.
- The three acceptance criteria through `AddRagNet`, each with MMR off and on where the order allows it.
- A pool of only ten-year-old documents with the default rate still puts the newer one first.
- A pool without dates keeps its order. A future date counts as now.
- The reranker scores the same number of candidates with rank mode on and off.
- The per-call half-life works without `UseTimeWeighting`, and is not applied twice when `Score` mode is
  registered. `UseTimeWeighting = false` wins over it.
- Zero and negative half-lives are refused, at registration and per call.
- Requests that differ in half-life, and hosts that differ in `Mode` or `RankK`, do not share a cached
  result. A request without any of them keeps its old key.
- With nothing registered the default chain returns what it returned before.

## Amendments

Chosen by the operator on 2026-12-29, while building step 1.

1. **RAPTOR runs inside reranking.** `Boost` sorts by `Score`, and `UseRaptor` placed it outside
   `RerankingBehavior`, so it undid the reranker as well. Its documentation already said that boosts
   settle before reranking. `UseRaptor` now places it directly inside. An explicit placement by the
   host still wins.
2. **CRAG's `Append` returns its results best first.** Web results came after three times `TopK` local
   ones and reached the answer only because parent-document retrieval sorted by `Score`. The union is
   now ordered by `Score`, and a local result wins a tie.
3. **Compression in retrieval keeps its place for now.** It runs before reranking, not after it as its
   documentation said. The documentation is corrected; moving the step is #1388.
4. **Decision 8 has an exception for future dates,** found in review. A future timestamp counts as now,
   so while the pool holds one, the newest age moves with the clock and the order can depend on the
   time of the query until that date passes. A cached result can then go out of date until its entry
   expires. Counting from the future date itself was rejected: one wrong far-future date would push the
   weight of every other result to zero. Step 3 tests such a pool at two query times.

Found while building step 3. Neither changes what was decided.

5. **Decision 7 with parent documents and without MMR.** Parent documents run between the new step and the
   reranker and ask it for three times the results, so "exactly the pool" would give the reranker a third of
   the candidates it scores without time weighting. The step passes on the count it scores without it. A
   `CandidateCount` or `MmrCandidateCount` the caller set is passed on unchanged, also when it is below `TopK`.
6. **Decision 13 also covers `FallbackMetadataKeys`.** They decide which results have a date, so the key
   gets them too. The key holds the values that apply to the call, not `Mode`: with a half-life per call two
   hosts that differ only in `Mode` return the same order and can share it.
