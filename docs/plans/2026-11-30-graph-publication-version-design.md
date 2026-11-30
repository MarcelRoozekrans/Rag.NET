# Ordering a document's ingest and delete, and versioning the graph's publications (#1129)

**Date:** 2026-11-30 · **Issue:** #1129 · **Approved by the operator:** 2026-11-30

## Intent

The reviews of #1127 found six races between graph removal and concurrent work. Two come from an
ingest and a delete of one document running at the same time. The other four come from the graph's
published state having no identity that writers and readers can compare. This design closes both
kinds.

## Findings it rests on

Checked against main at 0b2ef0fd.

- Items 1 and 4 are not specific to the graph. `PipelineIngestor.DeleteAsync` removes the document
  from the vector store, BM25, the parent store, the data manager, the version store, the scoped
  stores and the deletion hooks, with nothing ordering it against an ingest of the same document.
  Whatever that ingest writes after the delete stays: vectors, postings, graph rows and graph
  chunks. `docs/guide/ingestion.md` says there is no per-`DocumentId` lock in the pipeline.
- `GraphStoreGate` tickets order the start of a detection run, not the graph state it read, and
  they live in memory. `community_id` is renumbered by every run, so a report chunk cannot tell
  which publication it belongs to.
- The due flag in `CommunityDetectionBehavior` is in memory, so a smaller older run can clear the
  signal a failed newer run set.

## Decisions

1. **Per-document ordering in `PipelineIngestor`.** The ingestor keeps an async lock per
   `DocumentId`. `IngestAsync` holds it for the whole pipeline run, and `DeleteAsync` takes it, so a
   delete waits for the document's in-flight ingest and then removes everything that ingest wrote.
   Two ingests of one document run one after the other. The lock is in-process: separate processes
   writing one document still need ordering outside the library, such as Service Bus sessions. A
   delete can wait as long as one ingest of the document runs. The ingestion guide drops "not
   supported" for one process and keeps it for several.
2. **A store-held graph version.** `SqliteGraphStore` keeps a persisted version and bumps it on
   every write to entities, relationships or contributions. `GraphSnapshot` carries the version it
   was read at. `Community` gets a `Generation`: the snapshot version the run built it from. Both are
   new init properties, and `IGraphStore` gets default members, so the change is additive.
3. **Commits are ordered by snapshot version.** A run is refused at commit when the published
   communities' generation is newer than its snapshot. This replaces start tickets and closes items
   3 and 6.
4. **Reports carry their generation.** Each report chunk stores the generation in its metadata.
   Global search maps a chunk only when its generation equals the community's, and the guarded
   path also requires the same generation on both community reads. This closes items 2 and 5.
5. **Due is read from the store.** The store records the generation whose report set was
   published. Detection is due when that differs from the communities' generation, which replaces
   the in-memory flag.
6. **Two PRs.** The first adds Decision 1, in core Rag.NET and the docs. The second adds Decisions
   2 to 5, in Rag.NET.Graph and Rag.NET.GraphRag, and closes #1129. Both are additive fixes, so
   release PR #1130 does not wait for them.

## Tests to write first

- A delete issued while the same document's ingest is in flight completes after it, and leaves no
  vectors, postings, graph rows or graph chunks of that document.
- Two concurrent ingests of one document leave one copy of its postings.
- Ingests of different documents still run in parallel.
- A run whose snapshot is older than the published generation is refused, also when its ticket is
  newer.
- A smaller older run cannot clear a newer run's due publication.
- A report chunk from an earlier generation is not mapped, even with the same community id.
- A report republished with identical text between the two guarded reads is not mapped.
- The version survives reopening the SQLite store.
