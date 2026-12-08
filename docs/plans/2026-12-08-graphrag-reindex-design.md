# Re-indexing GraphRAG's chunk store with the documents (#1189)

**Date:** 2026-12-08 · **Issue:** #1189, extending #888 and #1186 · **Release:** a 3.x minor ·
**Approved by the operator:** 2026-12-08

## Intent

`ReindexStaleAsync` re-embeds stale documents in the main vector store only. GraphRAG keeps its
entity, relationship and community-report vectors in `GraphChunkStore`, and nothing re-embeds
them. After a model switch or a purpose-profile change, local and global search embed the query
the new way and compare it with graph vectors embedded the old way. Rankings degrade with no
error, and today the only fix is to re-ingest every document, which reruns entity extraction with
the LLM. This step makes the re-index cover the graph chunk store, re-embedding from the text it
already stores, as `EmbeddingPurpose.Document` through the registered purpose hook. Nothing public
is removed or changed; breaking changes wait for 4.0.

## Findings it rests on

Checked against main at 02309f8f.

- `GraphEntityExtractionBehavior` adds entity and relationship chunks to the ingest batch under the
  **document's own id**, with chunk indices `-1` to `-N`, contiguous: entities first, then
  relationships. It embeds them with the pipeline's embedder as `Document`, through the hook.
- `GraphChunkRoutingBehavior` moves every chunk carrying `graph_type` into `GraphChunkStore`,
  deleting the document's earlier graph chunks first. `StorageBehavior` runs after it and stamps
  the document from the chunks left in the batch. At ingest the stamp is therefore true for the
  graph chunks too: one embedder embedded both.
- The stamp goes false only in `ReindexStaleAsync`, `src/Rag.NET/Pipeline/RagPipelineReindexExtensions.cs:162`.
  It re-embeds the document's chunks from the data manager, which holds `ctx.Chunks` only, and
  restamps the document. The graph chunks under the same id keep their old vectors.
- **A pre-existing defect beside it.** `GraphChunkStoreBuilder.Use(IVectorStore)` accepts the
  document store itself, and `GraphProjectionRebuilder.RebuildAsync` handles that case explicitly.
  In that configuration the re-index's delete-first, `DeleteByDocumentIdAsync(documentId)`, also
  deletes the document's entity and relationship chunks, and nothing stores them again.
- Community reports are corpus-level. `CommunityDetectionBehavior` embeds `Community.ReportSummary`
  as `Document`, under `graphrag://communities/{generation}` since #1129, chunk indices `-1` to
  `-C`. `ReportPublication.PublishAsync` stores a set, marks its generation published and retires
  older ones; a graph store without a version uses the shared id `graphrag://communities`. Report
  chunks carry no stamp of any kind.
- `GraphProjectionRebuilder.RebuildAsync` re-embeds reports only by regenerating them with the LLM
  and publishing a new generation. It does not touch entity or relationship vectors.
- Core `Rag.NET` cannot reference `Rag.NET.GraphRag`. `IDocumentScopedStore`, #338, is the
  precedent for such a seam: an Abstractions interface, resolved as a collection, which a package
  registers without coordinating with core.
- Every bundled vector store implements `IChunkLookup`: in-memory, federated, resilient, Qdrant,
  PgVector, Azure AI Search, Weaviate, Chroma, Redis and Pinecone. The graph chunks' text and
  metadata can be read back by `(DocumentId, ChunkIndex)`.
- `ReindexResult` lists document ids in `Reindexed`, `ReportedStale`, `Failed` and `Unstamped`.

## Decisions

Each was put to the operator with options and chosen on 2026-12-08.

1. **A core participant interface.** A new public interface in Abstractions,
   `IReindexParticipant`, resolved as `IEnumerable<IReindexParticipant>`. `ReindexStaleAsync` calls
   every participant per document and once per run for corpus-level data. GraphRAG registers one in
   `UseGraphRag`. Rejected: a separate GraphRAG call the host must remember, which leaves the stamp
   wrong between the two calls; and extending `RebuildAsync`, which pays for an LLM report run on
   every model switch.

2. **Entity and relationship vectors follow the document stamp.** They are re-embedded whenever
   their document is, under the same `DocumentLocks.Shared` lock and before the stamp, so one
   stamp stays true for both. A graph failure fails the document, which keeps its old stamp, and
   the next run retries both. Fresh documents cost no extra read. Rejected: a stamp per graph chunk
   in its metadata, which costs one store lookup per document per run; and a second version-store
   entry per document, which every reader of `IEmbeddingVersionStore` would have to learn to skip.

3. **Two phases per document.** Because the graph chunk store may be the document store, a
   participant reads and embeds before core's delete and writes after core's store:

   ```csharp
   public interface IReindexParticipant
   {
       Task<IReindexWrite?> PrepareDocumentAsync(
           string documentId, ReindexEmbedding embedding, CancellationToken cancellationToken = default);

       Task<IReadOnlyList<ReindexOutcome>> ReindexCorpusAsync(
           ReindexEmbedding embedding, ReindexCorpusMode mode, CancellationToken cancellationToken = default);
   }

   public interface IReindexWrite
   {
       Task WriteAsync(CancellationToken cancellationToken = default);
   }
   ```

   `PrepareDocumentAsync` returns `null` when the participant holds nothing for the document.
   Per document, core then runs: read chunks, check the stamp, prepare every participant, embed the
   chunks, delete, store, sparse, write every participant, stamp. Names are provisional until the
   build; the shape is the decision.

4. **The embedding goes through core.** `ReindexEmbedding` carries the resolved model id, the
   current dimension, probed lazily as today, and one method, `EmbedDocumentsAsync(texts, ct)`,
   which batches by `IngestionOptions.EmbedBatchSize` and embeds as `EmbeddingPurpose.Document`
   through the run's `EmbeddingPurposeOptions`. A participant cannot pick another purpose or skip
   the hook. Core's own loop uses the same method.

5. **GraphRAG reads its chunks back by key.** For a document it looks up `(documentId, -1)`
   onward, in pages, until a page comes back short; indices are contiguous by construction. It
   re-embeds each chunk's stored text and stores it with its stored metadata under the same key,
   so the store's upsert replaces it in place. A graph chunk store without chunk lookup fails the
   document with a message naming `IChunkLookup`.

6. **Report sets carry a stamp in their metadata.** Detection writes `graph_embedding_model` and
   `graph_embedding_dimension` on every report chunk. In `ReindexCorpusAsync` GraphRAG reads the
   published generation from the graph store, looks up that set's chunks by key, and compares the
   stamp with the current model id and dimension. A stale set is re-embedded from its stored text,
   restamped and stored under the same generation id. No LLM call.

7. **A re-embed that loses a race with a publication undoes itself.** After storing, GraphRAG reads
   the publication state again. If its generation was retired meanwhile, it deletes what it stored
   under that generation's id, which the publisher would have deleted anyway. A set under the shared
   id, from a graph store without a version, is re-embedded under `DocumentLocks.Shared` on that id,
   and the shared-id publish path takes the same lock. Like the document lock, it holds within one
   process.

8. **Report sets show up in `ReindexResult` under their document id.**
   `graphrag://communities/{generation}` appears in `Reindexed`, `ReportedStale`, `Failed` or
   `Unstamped` as a document would. No new property. Rejected: separate result properties only
   GraphRAG fills.

9. **Without a data manager, stale report sets are only reported.** Same rule as documents: the
   run lists them in `ReportedStale` and writes nothing, so a run without a data manager stays a
   read-only check. `ReindexCorpusMode` carries that, and whether `IncludeUnstamped` is set.

10. **A report set without a stamp is unstamped.** Sets published before this release carry none,
    so they are listed in `Unstamped`, and re-embedded when `IncludeUnstamped` is set, the rule
    documents already follow.

11. **A new explicit overload; the DI overload resolves the participants.** One more
    `ReindexStaleAsync` overload takes `IEnumerable<IReindexParticipant>`, with every parameter
    required like #888's, so no existing call becomes ambiguous. The existing explicit overloads
    pass none, and their docs say they cover the main vector store only. Rejected: participants
    through the DI overload only, which leaves the gap for explicit callers.

12. **A one-off catch-up call.** Installs that already ran `ReindexStaleAsync` hold documents
    stamped current whose graph chunks were embedded the old way, and nothing records it. A public
    `GraphChunkReembedder.ReembedAllAsync` in GraphRAG re-embeds every graph chunk of every
    document the graph names, read from `GetFullGraphAsync` as the distinct `SourceDocumentId`
    values, each under its document lock, and the published report set, regardless of stamps. It
    returns a `ReindexResult`. The guide and the release notes name it as the one-time step after
    upgrading. Rejected: keeping the re-ingest advice, which reruns extraction with the LLM; and
    per-chunk metadata stamps, rejected in decision 2.

## Tests to write first

Each fails on main or does not compile there.

- A model switch, then `ReindexStaleAsync(services)` on a pipeline with `UseGraphRag`: every
  entity and relationship chunk of the stale document carries the new model's vector, its text and
  metadata unchanged.
- The same with a purpose hook registered: the graph chunks were embedded through the hook, as
  `Document`, as recorded by a spy generator.
- The graph chunk store is the document store: after the re-index the document's entity and
  relationship chunks are still there, re-embedded. This is the pre-existing defect.
- A participant that throws during prepare or write: the document lands in `Failed` and keeps its
  old stamp; with the failure gone, the next run re-indexes it.
- A fresh document: no participant is prepared, no graph chunk is read.
- Report sets: written by detection with the stamp; a stale set is re-embedded under its generation
  id; a fresh set is left alone; a set without a stamp lands in `Unstamped`, and is re-embedded with
  `IncludeUnstamped`; without a data manager a stale set lands in `ReportedStale` and nothing is
  written.
- A publication of a newer generation lands between the report re-embed's read and its store: the
  re-embedded chunks of the retired generation are gone afterwards. Through an internal test hook,
  as the Qdrant concurrency tests do.
- The shared-id report set of an unversioned graph store is re-embedded under the lock.
- The explicit overload with participants behaves like the DI overload; the existing explicit
  overloads call no participant.
- `ReembedAllAsync` re-embeds the graph chunks of a document whose stamp is current, and the report
  set whatever its stamp.
- A graph chunk store without `IChunkLookup`: the document fails with the message naming it.

## Build order

1. `IReindexParticipant`, `IReindexWrite`, `ReindexEmbedding`, `ReindexCorpusMode` and
   `ReindexOutcome` in Abstractions; core's loop on `ReindexEmbedding`, the two-phase calls, the
   corpus pass and the new overload. Core tests with a fake participant.
2. The report stamp in `CommunityDetectionBehavior`, then GraphRAG's participant, registered by
   `UseGraphRag`, with the document pass and the corpus pass.
3. `GraphChunkReembedder.ReembedAllAsync`.
4. Docs: in `docs/guide/ingestion.md`, remove the GraphRAG bullet from "What a hook cannot cover"
   and describe what the re-index covers in "Embedding versioning & re-indexing"; the one-time
   catch-up in `docs/guide/graphrag.md` and the GraphRAG package README; the feature ledger.
5. `pack-validate` locally: the new types are additions, so the package validation baselines from
   nuget.org need no new suppression.

## Amendments

Made during the build, 2026-12-08.

1. **Decision 7, the undo condition.** The re-embed of a versioned report set deletes what it
   stored when the graph store's current generation is no longer the set's, not only when the set
   is marked retired. A publisher commits the newer generation, deletes the older set, then marks it
   retired; a re-embed that stores between the delete and the mark would pass a "retired" check and
   leave the old set stored. Global search pairs report chunks with the current generation only, so
   a set of an older generation is never read either way. Put to the operator, who chose the
   current-generation check.
2. **Which set the corpus pass reads.** "The published generation" is the generation
   `GetReportPublicationAsync` returns, the one global search pairs chunks with. Generation 0, and a
   graph store without a version, mean the shared id `graphrag://communities`, re-embedded under its
   document lock.
3. **The shared-id lock covers every writer of that id.** Detection's unversioned publish, the
   empty-graph clear in `DetectNowAsync` and the router's unversioned report branch all take
   `DocumentLocks.Shared` on `graphrag://communities`.
4. **`DocumentLocks` and `EmbeddingModelIdentity` move to Abstractions,** still internal and in the
   same namespace. GraphRAG needs both: the lock for `ReembedAllAsync` and the shared id, the
   identity for the report stamp. An `InternalsVisibleTo` from core to GraphRAG clashes with
   GraphRAG's own linked `RagTelemetrySource`, and Abstractions already grants GraphRAG its
   internals. The test project `Rag.NET.GraphRag.Tests` is added to Abstractions'
   `InternalsVisibleTo` to hold the lock in a test.
5. **Names, final.** `IReindexParticipant`, `IReindexWrite`, `ReindexEmbedding` with `ModelId`,
   `GetDimensionAsync` and `EmbedDocumentsAsync`, `ReindexCorpusMode` with `ReportOnly` and
   `IncludeUnstamped`, `ReindexOutcome` with a `ReindexOutcomeKind` enum, and the public
   `GraphChunkReembedder`, which is the participant and carries `ReembedAllAsync`. Its constructor
   is internal; `UseGraphRag` registers one instance as itself and as the participant. The new
   explicit overload takes `participants` after `embeddingPurpose`.
6. **A corpus pass that throws** is listed in `Failed` under the participant's type name and
   logged, and the other participants still run. `GraphChunkReembedder` reports its own failures as
   outcomes, so this covers a participant that does not.
7. **`ReembedAllAsync`** lists a document in `Reindexed` only when it holds graph chunks, and
   embeds in `IngestionOptions.EmbedBatchSize` batches, taken as an optional argument.
8. **The report stamp's dimension** is stored as a string, as the generation key is, so every
   store round-trips it unchanged.
9. **Writes delete first.** Decision 5 assumed the store replaces a chunk stored again under its
   key. Dense `QdrantVectorStore` gives every write a random point id, so it does not. Put to the
   operator after CodeRabbit's review of #1195, who chose: a report set is replaced by deleting its
   id, then storing; a document's graph chunks in a separate store by deleting the document's id in
   that store, then storing; in a store shared with the documents, core's delete already removed
   them. `ReembedAllAsync` on a shared store stores without a delete, since the delete would remove
   the document's own chunks, and the guide says that dense Qdrant then keeps the old vectors too.
   Dense Qdrant's random point ids are filed as #1196.
10. **Missing graph chunks fail the document.** A write that fails after its delete leaves the
    document's graph chunks gone and its old stamp in place, and the retry found none and stamped
    it current. Put to the operator, who chose to fail it visibly: when a document has no graph
    chunks but the graph names it as the source of an entity, the document fails with a message to
    re-ingest it. The graph is read once per run, only when such a document turns up. Mind-map
    nodes, which have no chunks, are left out. This also covers a store that cannot read back every
    chunk, such as a federation whose primary has no chunk lookup.
11. **The documents the graph names** include those of a merged entity's `SourceChunkIds`, not only
    `SourceDocumentId`: `SqliteGraphStore` keeps one source document per entity but the union of the
    contributing chunks, so the catch-up reached only the last document to mention an entity.
12. **Second CodeRabbit round on #1195.** The documents known to have entity chunks are only the
    source documents of entities that are not mind-map nodes: a merged entity takes its type and
    source document from its last write but keeps every contributor's chunk ids, so a chunk id says
    nothing about who wrote chunks. `ReembedAllAsync` still lists every recorded document, mind-map
    rows included. The lookup must report `SupportsLookupOfEveryChunk`, since a write deletes before
    it stores and a partial read would lose what it missed. A generation-0 set on a versioned store is
    rechecked after its write too: a versioned publisher deletes the shared id without the lock.
13. **A known gap, filed as #1197.** After the third CodeRabbit round, one case stays silent: a
    document whose extracted entities were all merged into rows another document wrote last is not
    known to own graph chunks, so a write that fails after its delete leaves it stamped current
    without them. Closing it needs the graph store to report contributions per document, new
    public API. Put to the operator, who chose to document the gap, file it, and merge.
