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

## Decided during the build

Put to the operator on 2026-11-30, with labelled options.

8. **Global search always checks the current report.** `IVectorStore` deletes by document id only,
   and Decision 5 keeps every report chunk under one id, so a dropped report's chunk stays in
   `GraphChunkStore` until the next detection run. Global search now reads the communities its
   report chunks name and sends each one's current report, with or without a guard, and leaves out
   a chunk whose community holds none. That costs one graph-store read per global query. The
   constructor without guards gains an `IGraphStore` parameter for it.
9. **Breaking constructors, released as 3.0.0.** `GraphProjectionRebuilder` takes the
   `GraphChunkStore`, and the old three-argument constructor goes rather than staying with its
   known-wrong behaviour. The same release takes Decision 8's constructor change.

Where the build placed what the design describes:

- `GraphEntityExtractionBehavior` removes the document's graph data from the store before it
  extracts, also when extraction is disabled. `GraphChunkRoutingBehavior` replaces the document's
  graph chunks and, when the batch holds reports, the report set. The router is the only writer to
  `GraphChunkStore` during ingestion, so the extraction constructors did not change.
- Detection is due when a community has no report. That is read from the graph on each ingest, so
  no flag is shared between behaviours and a delete in another process is picked up as well.
- An entity whose last contribution goes is removed with its community memberships.
- Mind-map extraction writes a document's nodes before GraphRAG extraction, so the first graph
  writer in an ingest removes the document's earlier graph, once per store, and the second leaves
  it. Removing at the start of GraphRAG extraction alone deleted the map the same ingest wrote. Mind
  maps are replaced on re-ingest too, and `UseMindMapExtraction` registers the deletion hook, once
  alongside `UseGraphRag`.
- Review of #1127 raised three races between removal and report publication. The operator chose
  an internal guard on 2026-11-30: detection publishes its own report set; commit and publish run
  under one gate per graph store that GraphRAG's removals take; a run checks before committing that
  its members' text is unchanged, apart from additions; tickets stop an older run publishing over a
  newer one; and a stale run or a failed publish makes detection due. No public API changed apart
  from a new `CommunityDetectionBehavior` constructor that takes the `GraphChunkStore`.
- Third review round of #1127:
  - A due publication is its own flag, cleared only when a run publishes, so a retry that fails
    does not use it up.
  - A rebuild that read an empty graph checks again under the gate before clearing the report set.
  - The snapshot check compares each member's type too. A type change fails it even when it came
    from an addition, because the report prompt names the type.
  - `graphrag://communities` is reserved. `GraphOverwriteBehavior` now runs before
    `OverwriteBehavior` and refuses it before anything is deleted; the router refuses it as well,
    and the deletion hook passes it over.
  - Global search fetches from the chunk store when no handed-down report survives the check. The
    guarded path reads the communities again after loading provenance, and maps a report only if
    it is unchanged.
- Review after the third round, settled by the operator on 2026-11-30: five small findings fixed
  in #1127, two concurrency designs filed as #1129.
  - The snapshot check accepts a description only unchanged or with whole entries appended after
    the newline separator.
  - A rebuild whose chunk store is the document store leaves the live report set to the gated
    replacement.
  - Deleting a document while its own ingest is extracting, and a report removed and republished
    with identical text between global search's reads, are tracked in #1129.
- The fifth review, settled by the operator on 2026-11-30: the global report fetch doubles its
  bound while nothing it returns survives the check, three tests were tightened, and four more
  races, all wanting a version for the published graph state, went to #1129. The PR merges on
  green CI with those open.
