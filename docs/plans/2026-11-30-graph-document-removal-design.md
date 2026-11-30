# Removing a document from the graph (#1112)

**Date:** 2026-11-30 · **Issue:** #1112 · **Approved by the operator:** 2026-11-30

## Intent

Deleting or re-ingesting a document leaves its GraphRAG data behind. Since #1111 the graph guards
judge graph text by the document chunks it came from, so leftover text either hides merged entities
that other documents still support, or is judged by the wrong chunk when a re-ingest reuses a chunk
key. This design makes the graph follow the document: what a document contributed leaves with it.

## Findings it rests on

Checked against main at ae01997e.

- Nothing in `src/` calls `IGraphStore.DeleteByDocumentIdAsync`, and GraphRag registers no
  `IDocumentScopedStore`, so a delete never reaches the graph store or `GraphChunkStore`.
- `OverwriteBehavior` purges the document stores but not the graph. Re-ingest with or without
  Overwrite re-extracts and appends: entity descriptions grow, and relationships are a plain
  `INSERT`, so every re-ingest duplicates every edge.
- `SqliteGraphStore` keeps one row per entity. `source_chunk_ids` is the union of every
  extraction since #1123, but `source_document_id` is the last writer, the description is a
  concatenation with no record of who wrote which part, and `DeleteByDocumentIdAsync` filters on
  `source_document_id` only. It never touches the community tables.
- Community report chunks are stored under the id of whichever document triggered detection, so
  they pile up in `GraphChunkStore` across runs. `GraphProjectionRebuilder` writes reports to the
  document vector store and BM25 index instead of `GraphChunkStore`.
- `StorageBehavior` calls every `IDocumentScopedStore` after graph extraction has written its rows,
  so a graph store registered as one would delete what was just extracted.

## Decisions

1. **Per-document provenance.** A new table `entity_contributions` holds one row per entity and
   document: description and source chunk ids. An entity's description and chunk ids are derived
   from its contributions. Relationships stay one row per document, and a document's relationships
   are replaced on re-ingest instead of appended. Existing rows migrate as one contribution under
   their `source_document_id`; graphs built before #1111 still need re-ingesting, as the guide says.
2. **Removal on every ingest.** The graph extraction behaviour removes the document's contributions,
   relationships and graph chunks before it extracts, with or without Overwrite. That fixes the
   growing descriptions, the duplicate edges and the reused-chunk-key case from the #1123 review.
3. **Removal on delete through a new delete-only hook.** A small interface in Abstractions that only
   `PipelineIngestor.DeleteAsync` calls; GraphRag registers it. `IDocumentScopedStore` is not reused,
   because of `StorageBehavior`'s order. The change is additive.
4. **Stale community reports are dropped and re-detected.** Removing a document drops the report of
   every community that held one of its entities or relationships, at once and without an LLM call,
   and marks detection as due. The next ingest regenerates them. Until then the community has no
   report in global search.
5. **Report chunks under one fixed id.** Community report chunks are stored in `GraphChunkStore`
   under one fixed document id and replaced as a set on each detection run. `GraphProjectionRebuilder`
   writes them there too.
6. **`IGraphStore.RemoveDocumentAsync`** with a default implementation, so the interface change does
   not break other implementations. `SqliteGraphStore` overrides it with the contribution-aware
   removal.
7. **One PR** closing #1112, since the guards' guarantee holds only when every part is in.

## Tests to write first

- Delete a document that shares an entity with another: the entity stays with only the other
  document's description and chunk ids; an entity only it supported is gone.
- Re-ingest the same document, with and without Overwrite: description and edge count unchanged.
- Re-ingest with a reused chunk key: old graph text is gone before the guards see it.
- Delete removes the document's graph chunks and drops affected community reports.
- Report chunks do not accumulate across detection runs; the Rebuilder writes to `GraphChunkStore`.
- Migration: a legacy row reads back as one contribution under its `source_document_id`.
