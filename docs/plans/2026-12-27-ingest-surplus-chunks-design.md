# A re-ingest replaces the document in the vector store (#1368)

**Date:** 2026-12-27 · **Issue:** #1368, found in the review of #1366 · **Release:** 3.x patch ·
**Decided by the operator:** 2026-12-27, decisions 1 to 4

## Intent

A re-ingest without `IngestionOptions.Overwrite` upserts on `(documentId, chunkIndex)` and removes
nothing, so chunks the new version no longer has stay searchable: the tail of a document that got
shorter, and RAPTOR summaries of a tree that came out smaller. The ingest writes the new version
first and removes the surplus after, as `ReindexStaleAsync` does since #1366.

## Decisions

1. **Each writer removes surplus in its own index range.** Graph chunks carry the document's id with
   indices `-1..-n`, and `GraphChunkRoutingBehavior` writes them before `StorageBehavior` runs.
   Storage removes surplus at 0 and above only, the router below 0 only. This holds when both write
   to one store, also through two store objects over one collection, which code cannot detect. It
   also closes a gap: the router used to delete the document's own chunks from a shared store before
   the new ones were written. Rejected: removing everything under the id, which would delete the
   graph chunks the same ingest had just written.

2. **A store that cannot trim after the write deletes first,** as the re-index does. That is a store
   without `SupportsDeleteChunkIndexRange`, or one that holds sparse vectors it cannot clear. Every
   store in this library can trim. A store with only the tail delete still writes first when the
   document's chunks run from 0 without gaps. Rejected: upserting with a warning, which leaves the
   defect in place there.

3. **A new version without chunks keeps the old one, with a warning.** The pipeline stops before
   storage, as it did, and the guides document that. The warning names the document, `Overwrite` and
   `DeleteAsync`. Rejected: removing the old version, now or in 4.0.0.

4. **`Overwrite` keeps its meaning.** It deletes before parsing, so the old version is gone whatever
   happens next. The guides stop advising it for an ordinary refresh. Rejected: making it obsolete,
   or making it write first.

These follow from the four:

5. **A gap in the new indices is trimmed too.** `DocumentReplacement` used to delete first when the
   new chunks had a gap or a duplicate index, which would make a plain ingest less safe than it was.
   With the range delete it now removes each gap after the write, for every caller.

6. **Each document in a batch is replaced its own way.** One that must be deleted first no longer
   makes the others in the batch go first.

7. **A failed trim fails the ingest.** No version stamp or content hash is recorded, so a retry
   removes the surplus.

8. **Sparse vectors follow the re-index.** Those on the rewritten indices are cleared after the dense
   write. When storing the new ones fails, the chunks are dense-only, where they used to keep the
   sparse vectors of the old text.

9. **The graph re-embed keeps to its side too.** `GraphChunkReembedder` replaced everything under the
   document's id, which removed the document's own re-indexed chunks when two store objects reached
   one collection.

10. **Storage always runs the graph write, right after its own** and before it stamps the document.
    Storage may delete the whole document first, by decision 2, and nothing can tell for certain that
    two stores are one collection, or that two clients of it can delete the same things. The operator
    chose this on 2026-12-28 over a setting and over documenting the case. What a failed document write
    leaves depends on both stores. The router deletes nothing before storage runs when the graph store
    has the range delete; without it the old graph chunks go first. Storage deletes nothing before it
    writes when the document store can trim; without that, and when both write to one collection, its
    delete can take the old graph chunks along. Only when neither deletes first does a failed write
    keep the old chunks of both kinds. In the other cases the document lacks what was deleted until it
    is ingested again.

The review of the pull request added these:

11. **A batch emptied after chunking follows decision 3,** in every store. RAPTOR no longer empties it:
    a tree without a summary keeps its leaves, also with `StoreLeafChunks` off.

12. **A write to Azure AI Search that stores only some chunks fails.** The SDK reports it as a success
    unless asked, and the trim would then follow a write that had lost chunks.

## Limits

- The document lock is per process, so nothing orders two hosts that work on one document at the same
  time. Two ingests can interleave a write and a trim and lose the tail of the longer version, where
  they used to leave stale chunks; both report success. A delete on one host that falls between the
  document write and the graph write of an ingest on another leaves the new graph chunks behind.
  Ingesting or deleting the document again, once the other host is done, repairs either.
- An ingest makes one more delete call, two when its chunks do not start at 0, and one more per gap.
- Azure AI Search and Pinecone find what to trim with a lookup that lags behind writes, so two ingests
  of one document in quick succession can leave surplus of the first until the next ingest.
- Graph chunks an old version mixed into the document store sit below 0, so a plain re-ingest leaves
  them. `Overwrite` and `DeleteAsync` remove them. Azure AI Search and Qdrant also remove, on any trim,
  the document's records under a random key from an earlier version, those graph chunks included.
- `GraphChunkReembedder` still deletes a document's graph chunks before it writes them on a store
  without the range delete, because such a store may append instead of replacing by key. It skips the
  delete on a store it recognises as shared, through a federation or decorator too. A separate client
  of the same collection is not recognised, and the document's own chunks go. This was so before
  #1368, and the guide says to pass the same store.
- On a shared store without the range delete, one with only the tail delete included, the router can
  remove the old graph chunks only with the whole document. So a failed ingest loses the previous
  version there, and decision 11 does not hold: a batch without chunks of its own has none to put back.
- A custom behaviour that tags a chunk with `graph_type` has to number it below 0, or its surplus is
  not removed from the graph chunk store.

## Tests to write first

- A shorter version leaves no surplus vector, and a smaller RAPTOR tree no old summary.
- A failed write keeps the old version; a failed trim fails the ingest.
- Chunks that start above 0 or have gaps are trimmed around, after the write.
- A store with only the tail delete, one with neither, and a sparse store that cannot clear.
- GraphRAG in a shared store: both kinds of chunk survive an ingest, whatever each client can delete.
  With the range delete on both, both also survive a failed write. Without it, a failed ingest loses
  what was deleted first, by decision 10.
- A new version without chunks keeps the old one and warns; with `Overwrite` it does not warn.
