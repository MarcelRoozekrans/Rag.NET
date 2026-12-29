**Last updated:** 2026-12-30. Released: 3.17.0, with #1104 and #1386. **Next:** #1105, on
`feat/1105-time-weighting`. Finished work is in [STATE-archive.md](STATE-archive.md).

**Step 2 of #1104 merged** as #1375, `c7b3c809`, on 2026-12-28, a `feat`. Every library writer of the vector
store puts `embedding_model` on a copy of the chunk through `EmbeddingModelStamp`, GraphRAG's chunks and
conversation memory included, by the operator's choice in amendments 7 and 8 of the design. Writers
outside `StorageBehavior` get the identity from `ActiveEmbeddingModel`. `StampStoredChunksAsync` stamps
older chunks, and `IncludeUnstamped` finds those it cannot; it removes a current document's own stamp
before the first write. In a shared store GraphRAG hands its chunks to the run as `DocumentChunks`,
and it reads from the write target. CodeRabbit took four reviews.

**Step 3 of #1104 merged** as #1377, `3cca4018`, on 2026-12-29, a `feat`, by decision 11 and amendments
10 to 12 of the design. `RaptorSummaryReembedder.ReindexCorpusAsync` re-embeds the corpus tree and the
leaves of another model or width, without an LLM call, and lists them as `raptor://corpus-tree` and
`raptor://corpus-leaves`. `RaptorLeaf.EmbeddingModel` is the leaf store's new nullable column, and
`IRaptorLeafStore.UpdateEmbeddingsAsync` writes a vector only while the leaf still has the same text.
The tree is written in place, never deleted first. CodeRabbit took six reviews; from the third on every
finding was in the RAPTOR guide, about rollback, width changes and hosts without the sparse encoder.

**Step 4 of #1104, the last, merged** as #1380, `e84c58ef`, on 2026-12-29, a `feat`; #1104 is closed. Released
in 3.17.0. `SearchActiveModelOnly`, off in 3.x, limits the dense search of
`VectorStoreBehavior` and `EnsembleBehavior` to the active model through `ActiveModelFilter`, and puts
the model in both cache keys. `ActiveModelFilterException` is the refusal that multi-query passes on;
Weaviate and Redis throw it when they cannot filter on the key. `EmbeddingModelStartupCheck` counts
documents per other model and chunks without one. `ReindexStaleAsync` reports `ReindexProgress`. 4.0.0
turns the filter on, #1157. CodeRabbit took four reviews.

**#1367 merged** as #1385, `b4a617b6`, on 2026-12-29, a `fix`; #1367 is closed. Released in 3.17.0. The
operator chose the unfinished stamp over removing it: `ReindexStaleAsync` writes the run's model with
dimension 0 before the first write of every document it overwrites, and the real stamp at the end, so a
failed or cancelled document is stale for every model and every run retries it. The startup check counts
such documents apart, and `StampStoredChunksAsync` leaves their chunks alone. Amendment 14 of the design.
CodeRabbit took two reviews.

**#1105 is in progress,** chosen by the operator on 2026-12-29. [Its design](../plans/2026-12-29-reranker-relevance-time-weighting-design.md)
is approved: 13 decisions and four amendments. Three pull requests, in this order:
1. **Merged** as #1389, `2d35792a`, on 2026-12-29, a `fix`. Parent-document retrieval and FLARE keep the
   rank order, and rank fusion keeps the result it found first, `CompressedText` included. By the
   operator's choice `UseRaptor` places its retrieval step inside reranking, and CRAG's `Append` returns
   its results best first. Compression in retrieval runs before reranking; #1388 covers moving it. The
   FLARE benchmark arm has no pinned figure until it is measured again. CodeRabbit took four reviews.
2. **Merged** as #1392, `6e88af42`, on 2026-12-29, a `feat`. `SearchResult.RelevanceScore` on every surface,
   by decisions 1, 10, 11 and 12. Null after deep research with sub-queries. FLARE keeps each source's own
   value, as it does for `Score`, so after a lookahead the values can belong to different queries.
   CodeRabbit took four reviews; every finding was about what the guides say of the list order.
3. **In review**, on `feat/1105-time-weighting`, a `feat` that closes #1105: `TimeWeightingBehavior`,
   `TimeWeightedOptions.Mode`, `RankK` and `HalfLife`, and `RetrievalOptions.TimeWeightingHalfLife`, proto
   field 31, because gergroen's #1345 uses 30. `RankTimeWeighting.For` is the one place that decides
   whether a call is weighted by rank. Amendments 5 and 6 of the design: the candidate count with parent
   documents, and `FallbackMetadataKeys` in the cache key. After the merge: the 4.0.0 default of `Mode`,
   `Rank`, goes on #1157, and #1393 gets a comment that rank mode runs inside Lost-in-the-Middle.

**#1386 merged** as #1387, `25bc150f`, on 2026-12-29, a `fix`; #1386 is closed. Released in 3.17.0.
The operator chose the refusal. `RaptorSummaryReembedder` fails a document that has per-document
summaries when `DocumentReplacement.WritesFirst` says the store would delete it first, before anything
is embedded, stamped or deleted, with a message to re-ingest it. Only custom stores are affected.
GraphRAG needs no refusal: its retry already fails through the graph's contributions. Amendment 15 of
the design. CodeRabbit approved the first review without findings.

**#1381 merged**, `29b24d3d`, on 2026-12-29, a `fix` for both retrieval caches. Each key names every option
the cached search reads, and a test lists all of `RetrievalOptions`, so a new option has to join a key
or be exempted. The result cache is off when an `IRetrievalGuard` is registered. Released in 3.16.1.

**#1368 merged** as #1371, `8ebce46f`, on 2026-12-28, a `fix`, by [its design](../plans/2026-12-27-ingest-surplus-chunks-design.md);
#1368 is closed. An ingest writes the new version first and trims what it no longer has; a store that
cannot trim deletes first. Storage replaces indices from 0 up, GraphRAG those below 0: `ReplacedDocument`
holds the range. Storage always runs the graph write after its own and before the stamp, through
`DocumentReplacement.AfterVectorsStoredKey` in `IngestionContext.Extensions`. A version without chunks
keeps the old one and warns; `Overwrite` is unchanged. A partial write to Azure AI Search now fails.
CodeRabbit took five reviews; most findings were custom stores that can only delete whole documents,
and guide claims broader than the code.

**#1366 merged**, `733d87a3`, on 2026-12-27, a `fix`: step 1 of #1104, by [the approved design](../plans/2026-12-27-embedding-model-stamp-design.md)
and its amendments. `ReindexStaleAsync` keeps RAPTOR's per-document summaries, and replaces every
document in place through `DocumentReplacement`: write first, remove leftovers after.
`IReindexWrite.DocumentChunks`, `ReplacesDocumentsOwnChunks` and `IReindexParticipant.DocumentStore`
are the seam. `IWriteTargetLookup` reads chunks from the store the write reaches, a federation's
primary. A copy of the summaries in memory for a retry was tried and dropped: it went stale.

**#1352 merged** as #1365, `b20aa79d`, on 2026-12-26, tests only; #1352 is closed. In record mode `WireMockServerFixture`
disposed its server and rebound the same port, which another process could take in between. The
recording server now starts on a port of its own before the old one is disposed, so read `BaseUrl`
after `LoadCassettes`. Replay mode never rebinds: WireMock.Net binds port 0 itself.

**#1359, first part merged** as #1361, `5829baa3`, on 2026-12-26, a `fix`. `RegexOptions.NonBacktracking`
does not always find the same matches: it can skip all but the last, dotnet/runtime#139906, filed from
here, or find none, dotnet/runtime#138416, on .NET 10 and 11. So the operator revised the decision:
only built-in patterns run without a time limit, each checked; a configured PII, sitemap or heading
pattern keeps the backtracking engine and a second per match. That reverts #1358 for configured
headings, which 3.13.1 can miss. A generated regex on that engine takes the host's culture and default
timeout unless it says otherwise; `NonBacktrackingTimeoutTests` guards the timeout.

**#1359, second part merged** as #1363, `da2ed7ba`, on 2026-12-26, a `feat`; #1359 is closed.
`PiiDetectionOptions.FailOnTimeout`, off in 3.x and on in 4.0.0, #1157, throws `SanitisationFailedException`, reported as
`RagError.SanitisationFailed`. The injection guards get no option, because their pattern cannot time
out. Two `UsePiiDetection` calls now each keep their own options.

**#1072 merged** as #1355, `322d4891`, on 2026-12-26, a `feat`; #1072 is closed. It adds `chat` and
`embeddings` spans from the OpenTelemetry clients of Microsoft.Extensions.AI, which core now depends
on, a `retrieval` span in the seven vector store packages, and every attribute under `ragnet.` beside
its old name; #1157 lists what 4.0.0 removes. The container resolves an instrumented client, so tests
reach the registered one with `GetService`. CodeRabbit round 2: the security guide warns that message
capture records the prompt of `UseLlmPiiDetection`, which holds the text before redaction. It
ships in 3.13.0.

**#1346 merged**, `3455a9cb`, on 2026-12-26, a `feat` by gergroen, at the operator's request:
`RagNetTelemetryNames` in `Rag.NET.Abstractions` publishes the source and both meter names. **#1351
merged**, `c9244f09`, on 2026-12-25: the connector benchmarks use the generated JSON contexts.

**Reviews and forks:** after a branch update GitHub can carry an older CodeRabbit approval over to the
new head and report the PR clean. Compare the review's `submitted_at` with the head, and request a
review when CodeRabbit's check on it was skipped. A re-review without findings adds no second
approval; its summary comment names the covered commit. CI runs of a fork's PR wait for approval in
Actions after every push.

**#1298 merged** as #1349, `a81f50a4`, on 2026-12-25, a `fix`; #1298 is closed. Each of the eleven
REST connectors serializes through its own source-generated `JsonSerializerContext` and sets
`IsAotCompatible`, still on ZeroAlloc.Rest 1.3.4. On net10.0 the generated code turns a missing
`init` member into null, so response types coalesce. CodeRabbit round 1: Asana, Linear, Notion, Slack
and Zendesk fail a listing whose list is missing or null, because full cleanup deleted the unseen
documents. Round 2: the same for an issue's comments in Linear. CodeRabbit reviews at most 100 files.

**For 4.0.0, #1157:** `feat/zeroalloc-rest-4` holds the upgrade to ZeroAlloc.Rest 4, tested on
2026-12-25. It makes 22 generated public types internal, and the eight REST data providers yield
`TransportFailed` where they throw today; the operator chose both. It was cut before the review
rounds of #1349, so rebase it on main first, and it needs the suppression files.

**#1350 merged** as #1358, `c72a69ba`, on 2026-12-26, a `fix`; #1350 is closed. The heading patterns
of the book, legal and hierarchical strategies match without backtracking and without a time limit,
through `src/Shared/HeadingPattern.cs`; #1359 limits that to the built-in patterns. **#1357 merged**,
`0d89dd08`, on 2026-12-26: the merge rule in `AGENTS.md`.

**Merged on 2026-12-25:** #1339, `f56ca2ac`: ModelContextProtocol 2.5, MsgReader 6.2.2 and Whisper.net
1.9.6 on net11.0 only, because their net10.0 assets depend on 11.x runtime packages. #1340,
`805d396e`: tokenizers 1.0 in the Python benchmark, with the embedder ported. #1341, `1509554d`:
`CostTrackingChatClient` adds up every usage report of a stream, closes #1255. #1343, `85bea6af`:
`api-compat-title` names the breaking-title check and the `Main` ruleset now requires it, closes #1073.
#1342, `bcf23417`: removes the RAGNET0001 filter guard and embeds generated sources in the PDBs,
closes #1038 and #1069.

**3.11.2 released** on 2026-12-25: release PR #1347, `9c0e0abc`.

**3.12.0 released** on 2026-12-26: release PR #1354, `dda12568`, with #1346.
**3.13.0 released** on 2026-12-26: release PR #1356, `ec7991b8`, with #1355.
**3.13.1 released** on 2026-12-26: release PR #1360, `13321fd3`, with #1358.
**3.13.2 released** on 2026-12-26: release PR #1362, `73274aee`, with #1361.
**3.14.0 released** on 2026-12-27: release PR #1364, `2cc0606d`, with #1363.

**Open work:**
- gergroen's #1344 and #1345 add public API and need the operator's request before a merge.
- Features: #1107, #1108 and #1235, after #1105. #1107 and #1108 can reuse #1106's call budgets and
  #1103's `ModelFailureHandling`.
- The docs site's lockfile has 18 open npm alerts on 2026-12-29, one critical: websocket-driver,
  domutils, parse5 and css-what. No NuGet package is affected.
- #1393: deep research, FLARE and time weighting order the results after Lost-in-the-Middle has placed
  them, and the first two read its positions as ranks. Needs a decision on where the placement belongs.
- Blocked: #1207, remove the simulator's store-certificate override once dotnet/aspnetcore#70027
  ships.
- 4.0.0: every breaking change waits for #1157. Each one ships first as a non-breaking 3.x step.

**Operator rules** besides those in `AGENTS.md`: release PRs are the operator's to merge, and a red
check is re-run only on the operator's word.
