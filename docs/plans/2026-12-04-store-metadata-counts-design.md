# Metadata counts on the other vector stores, and Qdrant's write (#1162)

**Date:** 2026-12-04 · **Issue:** #1162, building on #1068 and #1071 · **Release:** a 3.x minor ·
**Approved by the operator:** 2026-12-04

## Intent

The startup count of untagged chunks (#1068) and `ragnet tag` (#1071) work only on the in-memory
store and pgvector. Every other bundled store makes the count log that no count is available, and
`ragnet tag` against Qdrant, the one other store the CLI can configure, exits 1. This step gives
the six other stores `IChunkMetadataCountable` and Qdrant `IChunkMetadataWritable`. No public API
is removed or changed.

## Findings it rests on

Checked against main at a41b69dd.

- `QdrantVectorStore` keeps each chunk's metadata twice: a serialized `metadata` payload field,
  which every read deserializes, and one typed `meta_<key>` payload field per entry, which search
  filters use. Point ids are random GUIDs. `QdrantSparseVectorStore` derives from it and keeps its
  sparse vectors on the same points.
- `AzureAISearchVectorStore` keeps metadata as a complex collection `metadata_entries` of
  `key` plus one typed sub-field, and filters with `metadata_entries/any(...)`.
- Weaviate keeps `metadata_json` and auto-schema `meta_<key>` properties. An `IsNull` filter needs
  `indexNullState`, which is fixed when the class is created, and this store does not set it.
- Redis indexes only the keys declared as `filterableMetadataKeys`; a missing-key query also needs
  `INDEXMISSING`. Each chunk is a hash under `{prefix}{documentId}:{chunkIndex}` holding the
  serialized metadata.
- Chroma's `where` has no exists operator, and its count takes no filter. Pinecone has no count by
  filter; this store already pages ids with `list`.
- `MetadataFilterMatcher.Matches` is typed equality on every filter entry, and the startup check and
  the guards read the deserialized metadata.

## Decisions

1. **Native counts where the store can express the predicate on existing data.**
   - Qdrant: `Count` with `exact`, the metadata filter's `must`, and `IsEmpty("meta_<key>")`.
   - Azure AI Search: a search for `*` with `$count`, size zero, and the filter
     `not metadata_entries/any(m: m/key eq '<key>')` joined to the metadata filter.
2. **A paged scan for Weaviate, Chroma, Redis and Pinecone.** Each pages through every stored
   chunk's serialized metadata, with a Weaviate cursor, a Chroma `get` with offset, a Redis `SCAN`
   of its key prefix and a Pinecone `list` plus `fetch`, and counts locally with
   `MetadataFilterMatcher.Matches`. It is exact, needs no schema change and works on existing
   indexes; it costs one pass over the store, and the startup check runs in the background. The
   operator chose this over native counts that would need new indexes, and over leaving the four
   unsupported.
   **Amended 2026-12-05, Redis:** an `FT.AGGREGATE * LOAD … WITHCURSOR` over the index replaces
   the `SCAN` of the key prefix. The aggregate reads exactly the hashes the index holds, the set
   search reads, while `SCAN` walks every key of a shared Redis and can meet keys of another type
   under the prefix, the reason the store's delete avoids it too. The operator chose this on
   2026-12-05.
3. **Qdrant's write scrolls, then sets both copies.** The points to change are selected by the
   metadata filter plus `IsEmpty("meta_<key>")`, or with `overwrite` by a `must_not` of the equality
   condition search already builds for that value. The write scrolls them with the `metadata`
   field, sets the new serialized metadata and `meta_<key>` on each point by id in batched
   `SetPayload` operations, and returns how many it changed. The dry run is a `Count` with the same
   filter. A filter-only `set_payload` was rejected: reads and the guards would not see the tag.
   Scroll and write are not one transaction: a chunk stored while the write runs may be missed, as
   with re-running the command.
4. **A collection that does not exist yet** counts zero, and the write changes nothing, without
   creating it, on every store.
5. **Two pull requests.** The first carries Qdrant's count and write and Azure AI Search's count;
   the second the four scanned stores with a shared scan helper.
6. **Docs.** `docs/guide/extending.md` lists the new implementers of both capabilities and says
   that the scanned stores pass over the whole store. The CLI README, the CLI guide and the security
   guide no longer say Qdrant cannot be tagged or counted.

## Tests to write first

Docker tier, like each store's other capabilities, mirroring the pgvector tests:

- the count counts only chunks without the key, applies the filter, and before the collection
  exists is zero and creates nothing;
- Qdrant's write fills only chunks without the key and keeps other metadata; with `overwrite` it
  replaces a different value but not an equal one; it applies the filter; the dry run predicts what
  the write then changes; a search filtered on the new value finds the tagged chunks, which proves
  the `meta_<key>` copy; before the collection exists both are zero and create nothing.

## Build order

Each step starts with its failing tests.

1. Qdrant's count.
2. Qdrant's write, and the CLI README.
3. Azure AI Search's count.
4. The docs, then the first PR.
5. The scan helper and the four scanned stores, in the second PR.
