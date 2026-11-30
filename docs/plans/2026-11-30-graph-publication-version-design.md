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
   Two ingests of one document run one after the other. The lock belongs to the ingestor instance,
   a singleton by default: other instances and separate processes writing one document still need
   ordering outside the library, such as Service Bus sessions. A delete can wait as long as one
   ingest of the document runs. The ingestion guide drops "not supported" for one ingestor and
   keeps it for several.
2. **A store-held graph version.** `SqliteGraphStore` keeps a persisted version and bumps it on
   every write to entities, relationships or contributions, in the same transaction as the write.
   `GraphSnapshot` carries the version it was read at: the rows and the version come from one read
   transaction, so a snapshot never pairs older rows with a newer version. Each publication also gets its own id from a second persisted counter, bumped on
   every commit, so two runs built from one snapshot still publish under different ids.
   `Community` gets a `Generation`: that publication id. The store records the snapshot version
   each publication was built from. The new members are init properties, and `IGraphStore` gets
   default members, so the change is additive.
3. **Commits are ordered by snapshot version.** A run is refused at commit when the published set
   was built from a newer snapshot than its own. A run built from the same version may replace it:
   both read the same rows, and the replacement publishes under its own id, so readers can still
   tell the two apart. This replaces start tickets and closes items 3
   and 6. The content check from #1127 stays beside it: a removal since the snapshot that changes
   text the run read gets the run refused, and additions pass. The check compares current text,
   so a removal followed by a re-ingest that restores the same text passes it; the reports then
   match the graph as it stands, which is what the check protects. A strict "store version unchanged"
   rule would refuse every run that overlaps any ingest, so under steady ingestion no report set
   would ever publish.
4. **Reports carry their generation.** Each report chunk stores the generation in its metadata.
   Global search maps a chunk only when its generation equals the community's, and the guarded
   path also requires the same generation on both community reads. This closes items 2 and 5.
5. **Due is read from the store.** The store records the generation whose report set was
   published. Detection is due when that differs from the communities' generation, which replaces
   the in-memory flag. "Due" means only that a publication is incomplete. What makes graph changes
   start detection is unchanged: the growth threshold, and a community without a report, which
   every removal leaves behind. A graph write that neither grows the graph past the threshold nor
   removes anything does not start a run, as today.
6. **Two PRs.** The first adds Decision 1, in core Rag.NET and the docs. The second adds Decisions
   2 to 5, in Rag.NET.Graph and Rag.NET.GraphRag, and closes #1129. Both are additive fixes, so
   release PR #1130 does not wait for them.

## Tests to write first

- A delete issued while the same document's ingest is in flight completes after it, and leaves no
  vectors, postings, graph rows or graph chunks of that document.
- Two concurrent ingests of one document leave one copy of its postings.
- Ingests of different documents still run in parallel.
- A run whose snapshot is older than the published set's snapshot is refused, also when its
  ticket is newer.
- A delete that completes between a run's snapshot read and its commit makes that commit fail.
- Two runs from one snapshot publish under different generations.
- A smaller older run cannot clear a newer run's due publication.
- A report chunk from an earlier generation is not mapped, even with the same community id.
- A report republished with identical text between the two guarded reads is not mapped.
- The version survives reopening the SQLite store.
- A write committed during a snapshot read appears in both the rows and the version, or in neither.
