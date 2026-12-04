# Bulk tagging of stored chunks in the CLI (#1071)

**Date:** 2026-12-04 · **Issue:** #1071, building on #1068 · **Release:** a 3.x minor ·
**Approved by the operator:** 2026-12-04

## Intent

Deny-by-default (#1068) hides every stored chunk without `allowed_roles`, or treats one without
`trust_level` as `untrusted`. Today the only way to tag a stored chunk is to ingest it again, which
recomputes its embeddings. This step adds a `ragnet tag` command that sets one of the two keys on
stored chunks in place, with a dry run, so an operator can prepare a corpus before 4.0 makes deny
the default. No public API is removed or changed.

## Findings it rests on

Checked against the branch at 70fdee94.

- `IChunkMetadataCountable.CountChunksMissingKeyAsync(key, filter, ct)` counts chunks without a key
  that match an exact-match metadata filter, with the semantics of `MetadataFilterMatcher.Matches`.
  The in-memory store and pgvector implement it; `ResilientVectorStore` and `FederatedVectorStore`
  forward it.
- `MetadataBehavior` writes `document_id` and `file_name` into every chunk's metadata, and data
  providers add `provider_id`, so an exact-match filter selects one document or one source.
- `RbacRetrievalGuard` reads `allowed_roles` as a comma-separated string. `TrustLevelRetrievalGuard`
  reads `trust_level` as a string and acts on `untrusted` and `external`; the guide documents
  `internal`, `external` and `untrusted`.
- The CLI builds its pipeline from configuration through `AddRagNetPipelineFromConfiguration`, which
  can register the in-memory store, Qdrant or pgvector, and no keyword index.
- No SQLite `IVectorStore` exists, though the issue names one.
- `PgVectorStore` keeps dense and sparse vectors on the same `rag_chunks` rows, so one `UPDATE`
  covers both. `InMemoryVectorStore` keeps separate dense and sparse copies of a chunk.
- A BM25 index, `SqliteBm25Index` or `InMemoryBm25Index`, keeps its own copy of each chunk with its
  metadata, and keyword or ensemble hits come from that copy.

## Decisions

1. **The command.** `ragnet tag <key>=<value> [--where <key>=<value>]... [--dry-run] [--overwrite]`.
   - Only `allowed_roles` and `trust_level` may be set; any other key is a usage error. A
     `trust_level` value must be `internal`, `external` or `untrusted`. An empty value is an error.
   - `--where` is exact match on a string value, repeatable, and every entry must match. Without
     `--where` the whole store is tagged. The issue's document id prefix is dropped: `--where
     document_id=<id>` selects one document and `--where provider_id=<id>` one source.
   - Without `--overwrite` only chunks that lack the key change. With it, a chunk whose value
     differs is changed too.
   - `--dry-run` reports how many chunks would change and changes nothing.
   - The result is JSON on stdout: the key, the value, whether it was a dry run, and the count.
   - A store without the capability exits 1 with a message naming the store type and the
     capability.
2. **A write capability, `IChunkMetadataWritable`,** in `Rag.NET.Abstractions`, beside
   `IChunkMetadataCountable` and shaped like it:
   - `bool SupportsMetadataWrite => true;` for decorators to override;
   - `Task<long> CountChunksToSetAsync(string key, MetadataValue value,
     IDictionary<string, MetadataValue>? filter, bool overwrite, CancellationToken)`;
   - `Task<long> SetChunkMetadataAsync(` the same parameters `)`, returning the number of chunks
     changed.
   A chunk changes when it matches the filter and lacks the key, or, with `overwrite`, holds a
   different value. The dry run uses `CountChunksToSetAsync`, so it is exact in both modes;
   `IChunkMetadataCountable` stays as it is. No embedding is recomputed.
3. **Which stores implement it here:** `InMemoryVectorStore`, updating both its dense and sparse
   copies; `PgVectorStore`, with one `UPDATE` that merges the key into the JSONB metadata;
   `ResilientVectorStore` and `FederatedVectorStore`, forwarding. The federated store supports the
   write only when every member does, and sums the counts. Like the count, neither the count nor the
   write creates a table that does not exist yet: both report zero. Qdrant joins #1162, which
   already covers its count; until then the command tells a Qdrant user it is not supported.
4. **The keyword index copy stays out of scope.** The CLI cannot reach a BM25 index, and a library
   host that has one must re-ingest to retag it. The guide and the CLI README say so, and one issue
   tracks the same capability on both BM25 indexes: #1166.
5. **Docs.** `docs/guide/security.md` points to the command from the deny-by-default section;
   the CLI README documents it; `docs/guide/extending.md` lists the capability and its
   implementers. #1071's body is corrected about SQLite.

## Tests to write first

- Argument parsing: the `key=value` positional, repeated `--where`, `--dry-run`, `--overwrite`.
- The command against a fake store: rejects another key, a bad `trust_level`, an empty value or a
  malformed `--where`; the dry run calls only the count; the write returns the count; a store
  without the capability gives the clear error.
- In-memory store: fills missing keys only, overwrites only with `overwrite`, honours the filter,
  updates the sparse copy, the dry-run count matches what the write then changes, and the chunk the
  caller stored is not mutated.
- Resilient and federated forwarding, as for the count.
- pgvector, Docker tier: the same cases as in memory, and no table means zero without creating one.
- The CLI process test: `ragnet tag` against the in-memory store prints the JSON result.

## Build order

Each step starts with its failing tests.

1. `IChunkMetadataWritable` and the in-memory store.
2. The resilient and federated forwarding.
3. pgvector.
4. The CLI parsing and `TagCommand`.
5. The docs, the issue body and the BM25 follow-up issue, #1166.
