# Ordering a document's ingest and delete, and versioning the graph's publications (#1129)

**Date:** 2026-11-30 · **Issue:** #1129 · **Approved by the operator:** 2026-11-30; revised
Decisions 2 to 5 approved 2026-12-01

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
2. **A store-held graph version and publication record.** `SqliteGraphStore` keeps a persisted
   graph version, bumped in the same transaction as every write to entities, relationships or
   contributions. `GetFullGraphAsync` reads the rows and the version in one read transaction, and
   `GraphSnapshot` carries that version, so a snapshot never pairs older rows with a newer version.
   A second persisted counter gives each committed publication its own id, its generation, so two
   runs built from one snapshot still publish under different ids. `Community` gets a `Generation`
   init property. A `report_publications` table records, per generation, the snapshot version it was
   built from and whether its report set is published or retired. `IGraphStore` gets default
   members that report no version; a store without one keeps today's in-process gate and tickets.
   The change is additive.
3. **The version check and the commit are one conditional write.** Revised for gap 1:
   `GraphStoreGate` is per store instance, so two instances on one database could commit out of
   order. The run reads the graph version, runs the content check from #1127, and then calls one
   store method that, inside a single write transaction, refuses when the published set was built
   from a newer snapshot than the run's, or when the graph version moved since the check read it.
   Otherwise it writes the communities, takes the next generation and records the publication.
   SQLite serialises write transactions across connections and processes, so the check and the
   commit cannot interleave with another instance's commit or removal. When only the version moved,
   the run repeats the content check, up to three times; a run still refused then counts as refused.
   A run built from the same snapshot version as the published set may replace it, under its own
   generation. Tickets go for stores with a version. Additions pass the content check and removals
   that change text the run read fail it, as in #1127; a strict "version unchanged since the
   snapshot" rule would refuse every run that overlaps any ingest.
4. **Reports carry their generation, and each generation has its own document id.** Revised for
   gaps 2 and 4. Each report chunk stores `community_generation` in its metadata and is stored under
   `graphrag://communities/{generation}`, not the one shared id. `IVectorStore` deletes only by
   document id, so with one shared id two instances replacing the set out of order could leave the
   older set live while the store records the newer one as published. Publishing is one routine:
   store the chunks under the generation's id, mark the generation published only if it is still
   the communities' generation, then delete the ids of every other recorded generation and of the
   legacy `graphrag://communities` id and mark those retired. A publisher that finds its generation
   superseded deletes its own chunks. `GraphChunkRoutingBehavior` gets an overload that takes the
   graph store and runs this routine for report chunks, so the path without a report store is
   ordered by the same record; its constructor without a graph store becomes `[Obsolete]`. Global
   search maps a chunk only when its generation equals the community's, and the guarded path also
   requires that generation on both community reads. The `graphrag://communities` prefix is
   reserved. Legacy data: communities written before the change have generation 0 and no
   publication record, and legacy chunks carry no generation. A legacy chunk maps only to a
   generation-0 community by `community_id`, as today, so global search keeps working after the
   upgrade; the missing publication record makes detection due, so the next ingest republishes and
   retires the legacy set.
5. **Due is read from the store, with a persisted retry mark.** Revised for gap 3. Detection is due
   when the communities' generation has no published report set, or when a retry mark is newer than
   the published set. A run refused by the content check, or whose publication fails, records the
   graph version it was refused at as the retry mark; a publication clears the mark only when it was
   built from that version or a newer one. So a delete that cleared no report still gets a retry,
   and a smaller older run cannot clear a newer run's mark. What starts detection is unchanged: the
   growth threshold, a community without a report, and due.
6. **Two PRs.** The first adds Decision 1, in core Rag.NET and the docs. The second adds Decisions
   2 to 5, in Rag.NET.Graph and Rag.NET.GraphRag, and closes #1129. Both are additive fixes, so
   release PR #1130 does not wait for them.

## Tests to write first

- A run whose snapshot is older than the published set's snapshot is refused, also when its
  ticket is newer, and also when the two runs use separate store instances on one database file.
- A removal committed between a run's content check and its commit, through a second store
  instance, makes that commit refuse.
- A delete that completes between a run's snapshot read and its commit makes that commit fail, and
  leaves a retry mark that makes the next ingest detect, also when the delete cleared no report.
- Two runs from one snapshot publish under different generations.
- A smaller older run cannot clear a newer run's retry mark.
- Two publications finishing out of order leave only the newer generation's chunks, and the record
  names it.
- A report chunk from an earlier generation is not mapped, even with the same community id.
- A report republished with identical text between the two guarded reads is not mapped.
- Report chunks routed through `GraphChunkRoutingBehavior` follow the same record.
- Legacy: a store opened from a pre-change file reports detection due, legacy chunks still map to
  its generation-0 communities, and the first publication retires them.
- The version and the publication record survive reopening the SQLite store.
- A write committed during a snapshot read appears in both the rows and the version, or in neither.

## Decided during the build

- The graph version moves on `AddEntitiesAsync`, `AddRelationshipsAsync` and `RemoveDocumentAsync`.
  Page-rank scores and communities are derived from the graph, so writing them leaves it alone;
  otherwise every run's own page-rank write would make its commit refuse.
- A decorator that forwards `GetFullGraphAsync` but not `GetGraphVersionAsync` hands detection a
  versioned snapshot over a store that answers with the defaults. Detection treats such a snapshot
  as unversioned and keeps the in-memory gate and tickets for it.
- Without a report store, detection marks nothing at the commit. `GraphChunkRoutingBehavior`,
  given the graph store, stores the chunks and only then marks the generation published, so a
  failed store leaves the publication due. The router's constructor without the graph store
  refuses a batch with generation-stamped report chunks before writing anything: it could never
  mark the generation published, and detection would run on every ingest. Operator's choice,
  2026-12-01, after CodeRabbit's review of #1135.
- `SetCommunitiesAsync` writes outside the publication record, so its communities are
  unversioned: generation 0 whatever they carried, and the current generation goes back to 0,
  which makes a report set due. The generation counter is kept. Found by CodeRabbit on #1135.
- A publisher whose generation was superseded while it stored returns as discarded, so
  `DetectNowAsync` reports zero communities for it.
- `AnOlderRunFinishingLastDoesNotReplaceANewerReportSet` now runs on a store hidden behind a
  decorator without a version, to keep the ticket path covered. With a version, a run from the same
  snapshot may replace the set, which `ARunFromTheSameSnapshotFinishingLastReplacesTheSetUnderItsOwnGeneration` pins.
- Not written as a test: a write landing during a snapshot read. `GetFullGraphAsync` runs to the end
  on its connection without yielding, so a test cannot interleave a write; the read transaction
  around rows and version is what keeps them together.
- Second CodeRabbit round on #1135: a run refused by the content check reads the version again
  for its retry mark, since the removal can land during the check. A rebuild that read an empty
  graph rereads the entities after taking its check version, and commits nothing once any exist.
  Running detections are counted, not flagged, so a due publication or missing report starts a run
  only when none is running. Only `graphrag://communities` and that id followed by `/` and digits
  are reserved; other ids below the prefix stay document ids.
