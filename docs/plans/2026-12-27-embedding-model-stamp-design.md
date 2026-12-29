# Embedding model stamps on chunks, and search that respects them (#1104)

**Date:** 2026-12-27 · **Issue:** #1104, extending #888, #1114 and #1189 · **Release:** 3.x minors ·
**Approved by the operator:** 2026-12-27

## Intent

After a switch of embedding model, old and new vectors sit in one store and are scored against the
same query vector. Those scores mean nothing, and nothing reports it at search time. This work
stamps every stored chunk with its model, lets vector search skip chunks of another model, reports
at startup how much is left to re-embed, and adds progress to the existing re-index. Nothing public
is removed. The new filter is off in 3.x.

## Findings it rests on

Checked against main at b20aa79d.

- `IEmbeddingVersionStore` holds one stamp per document, model id and dimension, outside the vector
  store. No chunk carries a stamp, and no search reads one.
- `ReindexStaleAsync` stamps each document when it is done. A cancelled run therefore resumes at the
  first unfinished document. It reports no progress.
- pgvector and Qdrant fix the vector width per collection, and the in-memory store skips a vector of
  another width. On those the filter matters for two models of the same width, such as a quantized
  and an fp32 export.
- `SearchOptions.MetadataFilter` tests equality only. It cannot ask for "this model or no stamp".
- `IChunkMetadataWritable` sets metadata in place on the in-memory, pgvector and Qdrant stores, and
  through the resilient and federated wrappers. Azure AI Search, Weaviate, Chroma, Pinecone and
  Redis do not implement it.
- Redis accepts only `[A-Za-z0-9_]` in a filterable key, and throws on a filter over a key that was
  not declared when the index was made.
- **A defect in what exists, reproduced with a failing test.** RAPTOR stores per-document summaries
  under the document's own id, and the data manager never receives them. `ReindexStaleAsync` deletes
  the document from the vector store and stores the data manager's chunks, so the summaries are
  lost while the document is listed in `Reindexed`. With `StoreLeafChunks` off, the same run also
  adds the leaves the host chose not to store.
- The corpus RAPTOR tree, `raptor://corpus-tree`, has no version stamp and is not in the data
  manager. No re-index reaches it, or the vectors in the RAPTOR leaf store.

## Decisions

Decisions 1 to 4 were put to the operator with options and chosen on 2026-12-26. The rest were
approved with this record.

1. **#1104 is the next feature.**

2. **Stamp every chunk, filter by option.** With `UseEmbeddingVersioning` on, each chunk written to
   the vector store gets the metadata key `embedding_model`, holding the same identity the document
   stamp holds, purpose profile included. A new `EmbeddingVersioningOptions.SearchActiveModelOnly`,
   off in 3.x, makes vector search return only chunks with the active identity. Rejected: a stamp
   with a warning only, and no chunk stamp at all.

3. **Old chunks are stamped once, without re-embedding.** Rejected: hiding them until a re-index,
   and an "or is missing" filter in every store.

4. **Re-embedding stays in `ReindexStaleAsync`.** It gains progress. Rejected: a second, per-chunk
   `IReembedder` with a new store capability.

5. **The stamp goes on a copy, in the vector store only.** The data manager and the keyword index
   keep the chunk as it was, so keyword search still finds chunks of every model. The key joins
   `ReservedMetadataKeys`, so a connector that writes `embedding_model` itself fails at ingest, as
   for every reserved key. The release notes name it.

6. **Where the filter applies.** `VectorStoreBehavior`, and the dense arm of `EnsembleBehavior`. The
   BM25 and sparse arms do not get it, since the dense model does not make their data. A native
   hybrid query takes one filter for both halves, so on Azure AI Search and Weaviate it also hides
   old chunks from the keyword half until they are re-embedded; the guide says so. A caller's own
   filter on `embedding_model` is combined with it, so another value returns no dense results.

7. **An unknown identity fails the search.** With the filter on and no resolvable model identity,
   retrieval throws and names `EmbeddingVersioningOptions.ModelId`. Searching unfiltered would drop
   the guarantee without a sign.

8. **The one-off call uses what the version store knows.** `StampStoredChunksAsync(services,
   unstampedModelId, ct)` writes each document's recorded model on its chunks, by a filter on
   `document_id`. Chunks that still have no stamp get `unstampedModelId` when it is given, and are
   otherwise counted in the result. It never replaces a stamp. RAPTOR summaries carry no
   `document_id`, so they fall in the second group; the guide says to run the call before switching
   models. A store that cannot set metadata gets a `NotSupportedException` that points to
   `ReindexStaleAsync` with `IncludeUnstamped`.

9. **The startup check counts documents per model.** The version store already holds that, so no
   store needs a new capability. It logs a warning with the number of documents per model that is not
   active, and the number of chunks without a stamp where the store can count them. It runs in the
   background, as the untagged-chunk check does, and never stops the host.

10. **Progress through a new overload.** `IProgress<ReindexProgress>` reports documents done, the
    total to do and the current document id. Existing overloads keep their signatures.

11. **RAPTOR joins the re-index as a participant,** as GraphRAG did in #1189. `UseRaptor` registers
    an `IReindexParticipant`.
    - Per document it reads the summaries by key before the delete, starting above the highest chunk
      index the data manager holds. It re-embeds their stored text and stores them again with their
      metadata, sparse vectors included. With `StoreLeafChunks` off the run stores the summaries alone.
      A store that cannot look up every chunk fails the document, before anything is deleted.
    - Per run it re-embeds the leaves and the corpus tree when their stamp is not the active model.
      The leaf store records the model in a new nullable column. No LLM call is made. Leaves are
      embedded separately from the chunks they copy, so a corpus-scope re-index embeds each leaf
      twice, unless the embedding cache is on.

12. **4.0.0 turns the filter on by default,** added to #1157. In 3.x the startup warning names the
    option when stale documents exist and the filter is off.

## Not in this work

- **GraphRAG's own searches do not get the filter.** `ReindexStaleAsync` already re-embeds the graph
  chunks with their document. Between a model switch and the re-index, graph search still compares
  old vectors with new queries; the guide says so.
- **Persistent conversation memory** keeps its own store and has no re-index.
- **Members of a federated store filled by another application** carry no stamp, so the filter hides
  them. The guide says to leave the option off there.

## Acceptance criteria of the issue

| Criterion | Met by |
|---|---|
| After a switch, dense search skips old chunks and keyword search finds them | Decisions 2, 5 and 6, except native hybrid |
| After the re-embed, every chunk carries the new id and dense search covers it | Decisions 4 and 11 |
| A cancelled run resumes without redoing finished work | Per document, as today; a test pins it |
| Two exports of one model can be told apart | `EmbeddingVersioningOptions.ModelId`, as today |

## Build order

Each step is one pull request with its failing tests first.

1. `fix`: the RAPTOR participant for per-document summaries. It repairs data loss and needs nothing
   from the later steps, so it ships first.
2. `feat`: the stamp on every write to the vector store, by ingest, re-index and the RAPTOR rebuild,
   and `StampStoredChunksAsync`.
3. `feat`: the corpus tree and the leaves in the RAPTOR participant.
4. `feat`: `SearchActiveModelOnly`, the startup check and progress. This closes #1104.

Step 3 comes before step 4, because the filter would otherwise hide a corpus tree that nothing can
re-embed.

## Tests to write first

- A re-index of a document with RAPTOR summaries keeps them, with new vectors and the same metadata.
  This one exists and fails on main.
- The same with `StoreLeafChunks` off: only summaries are stored afterwards.
- A store without chunk lookup: the document lands in `Failed`, and its chunks are still there.
- An ingested chunk carries the stamp in the vector store and not in the data manager or BM25 index.
- `StampStoredChunksAsync` over documents of two models writes each its own, replaces no stamp, and
  counts what is left.
- A corpus tree and its leaves of another model are re-embedded once, with no chat call.
- With the filter on, a chunk of another model with the same width is absent from dense results and
  present in keyword results. After the re-index it is back in the dense results.
- The filter on with no identity throws; with the filter off nothing changes.
- A run cancelled after the first document re-embeds only the others when it is started again.
- Filtering on the stamp against pgvector, Qdrant and Redis in the Docker tier, Redis with the key
  declared.

## Amendments

1. **Decision 11, a write that fails after the delete.** Found while building step 1, 2026-12-27.
   The summaries exist only in the vector store, so deleting the document first can lose them. The
   first version kept a copy in memory for a retry. Review found several ways for that copy to go
   stale and bring back old summaries, and the operator chose to overwrite in place instead. A
   participant hands its chunks to the run as `IReindexWrite.DocumentChunks`, and the run replaces
   the document through `DocumentReplacement`, which writes first and trims after where the store
   can delete a range of indices. This changes the re-index of every document, not only RAPTOR's.
   Any other store, or a set of stored chunks numbered with gaps, still has the document deleted first. A collection
   recreated for another vector width has no summaries left to read, so those documents are
   re-ingested. A half-written document looks fresh after a switch back to the old model: #1367.
   A federation is read through its primary, because that is where the write goes.

The amendments below come from the review of step 1, 2026-12-27. They correct steps 2 and 4.

2. **Decision 8, `unstampedModelId` never guesses between models.** RAPTOR summaries lack
   `document_id`, so one value for every leftover chunk is wrong when the documents have different
   recorded models. The call writes `unstampedModelId` only when every recorded document stamp names
   that same model, or there are none. Otherwise it leaves the leftover chunks alone and returns
   their number.
3. **Decision 8, the way out for chunks the call cannot stamp.** `IncludeUnstamped` skips a document
   whose own stamp is current, although its chunks may lack the new one. From step 2 on, a run with
   `IncludeUnstamped` also reads the document's first chunk and its first summary by key, and
   re-indexes the document when either has no `embedding_model`. That covers the stores that cannot
   set metadata, and the leftover summaries of amendment 2. It costs one lookup per document, only
   with the option on.
4. **Decision 2, exact matching on Weaviate.** Auto-schema gives a `meta_*` property `word`
   tokenization, so two identities that share tokens would match each other. The store creates
   `meta_embedding_model` with `field` tokenization, on new and existing classes, before the first
   stamp is written.
5. **Decision 2, existing Redis indexes.** An index cannot gain a filterable key. Turning the filter
   on needs `embedding_model` in `filterableMetadataKeys`, a recreated index and a re-ingest. The
   guide says so next to the option.
6. **Tests added for these.** Weaviate with two identities that share tokens; an existing Redis index
   without the key; a document with a current stamp and unstamped chunks under `IncludeUnstamped`;
   leftover summaries of documents with different models.

The amendments below come from step 2, 2026-12-28. The operator chose 7 and 8 from options.

7. **Decision 2, GraphRAG's chunks get the stamp in any store.** The design did not say. Entity,
   relationship and report chunks go to `GraphChunkStore`, which can be the document store or a
   second client of its collection, and nothing can tell that from a separate store. So every graph
   chunk write stamps, shared or not. `GraphChunkReembedder` stores chunks with the metadata it read
   back, so it replaces the stamp, or the old model's name would stay on a new vector. Graph searches
   still get no filter.
8. **"Not in this work", conversation memory gets the stamp.** The reason given there is wrong:
   `UsePersistentMemory` writes each exchange to the registered document store. Without a stamp every
   new exchange would add to the count of unstamped chunks. Memory still has no re-index.
9. **Decision 8 and amendment 3, details settled while building.** On a federation the call stamps the
   primary only, because the version store records what was written there. `IncludeUnstamped` also
   reads the first graph chunk, index -1, which follows from amendment 7. On a store that cannot read
   every chunk back the run cannot tell, so it logs one warning and leaves current documents alone.
   A document re-indexed this way has a current stamp already, so the run removes it before the first
   write. Otherwise a failure halfway would leave a document that looks finished. In a shared store
   GraphRAG hands its chunks to the run as `DocumentChunks`, as RAPTOR does, because the run used to
   remove them before GraphRAG wrote the new ones.

The amendments below come from step 3, 2026-12-28. The operator chose 10 and 11 from options.

10. **Decision 11, the leaf store has an id of its own in the result.** The run lists it under
    `raptor://corpus-leaves` and the tree under `raptor://corpus-tree`, so one can fail or lack a
    stamp without hiding the other.
11. **Decision 11, a corpus summary records its vector width.** One model name can cover two widths.
    A leaf's vector shows its width, but a store returns the tree's chunks without vectors, so each
    corpus summary gets the metadata key `raptor_embedding_dimension`. A tree without the key is
    judged by its model only.
12. **Decision 11, details settled while building.** Leaves are updated only while they still have
    the text that was embedded, through the new `IRaptorLeafStore.UpdateEmbeddingsAsync`, so a
    document deleted meanwhile, or replaced with other text, also by another host, is safe without its lock. A store
    without that method fails with a message. Known stale leaves are re-embedded even when others have
    no model, and the id then stays in `Unstamped`. The tree is read and written under the lock a
    rebuild uses, and its writes ignore cancellation, because the summaries name the new model from
    the first write on. The tree is written in place and never deleted first, unlike a document in
    amendment 1: the same keys get the same text, so nothing has to go. A store that can delete no
    tail does not promise to replace by key, so there the tree fails and stays. The tree is looked for under either scope. `SqliteRaptorLeafStore` now
    serialises its calls: its one connection could already collide under concurrent ingests.

The amendment below comes from step 4, 2026-12-29.

13. **Decisions 6, 7, 9 and 10, details settled while building.** Both retrieval caches hold search
    results, so with the filter on the active model joins their keys. Multi-query skips a variant
    whose search fails, which would report a wrong configuration as no results, so it rethrows an
    unresolvable identity and a store's refusal to filter on the key. The filter needs an identity but no version store: a host that only searches has nothing to
    record. The startup check resolves its services in the background, because the SQLite version
    store opens its file in its constructor. It logs one warning for the documents and one for the
    chunks. Progress has an overload on the container and one on the explicit dependencies. A run
    with `IncludeUnstamped` lists the documents without a stamp before the first document, so the
    total holds them. Weaviate refuses a search that filters on the key when the property is not text
    with `field` tokenization, and answers with nothing while the class has no such property.

The amendment below comes from #1367, 2026-12-29. The operator chose it from options.

14. **A document gets an unfinished stamp before its first write.** It replaces the removal in
    amendment 8 and closes the gap in amendment 1. The stamp is the run's model with dimension 0,
    which no model has, so the document is stale for the new model and for the old one until the real
    stamp is written. It covers every document the run overwrites. Removing the stamp instead was the
    alternative: a failed or cancelled document would then wait for a run with `IncludeUnstamped`.
    The startup check counts unfinished documents apart, and `StampStoredChunksAsync` leaves their
    chunks alone, because the stamp names the new model while a chunk without one is older.

The amendment below comes from #1386, 2026-12-29. The operator chose it from options.

15. **A document with per-document summaries is refused on a store that deletes first.** Amendment 1
    let the run delete such a document and write it again. After a failed write the summaries were
    gone, and the retry found none and reported the document as re-indexed. RAPTOR now fails the
    document while it prepares, before the embedding, the unfinished stamp and the delete, with a
    message to re-ingest it, as decision 11 does for the corpus tree. Whether a store deletes first
    is asked of `DocumentReplacement`, which also makes that choice for the write. Recording the
    number of summaries per document was the alternative. GraphRAG's chunks in a shared store are
    not refused: the graph records which documents contributed, so a retry that finds no chunks
    already fails with a message to re-ingest.
