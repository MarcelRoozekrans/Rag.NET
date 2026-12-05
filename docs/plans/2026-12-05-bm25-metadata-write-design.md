# Setting chunk metadata in place on the BM25 indexes (#1166)

**Date:** 2026-12-05 · **Issue:** #1166, building on #1071 and #1068 · **Release:** a 3.x minor ·
**Approved by the operator:** 2026-12-05

## Intent

`ragnet tag` and `IChunkMetadataWritable` (#1071) change the vector store's copy of a chunk's
metadata. A BM25 keyword index keeps its own copy, and keyword and ensemble hits read that copy, so
after tagging the store a keyword hit of the same chunk still has no `allowed_roles`: with
`Untagged` unset or `Allow` it reaches every caller, with `Deny` it reaches none. Today the only fix
is to re-ingest. This step lets both bundled indexes take the same write, gives hosts one call that
tags both copies, and makes the startup check count the index too. Nothing public is removed or
changed; the operator wants this non-breaking because breaking changes wait for 4.0.

## Findings it rests on

Checked against main at 4eba8829.

- `IChunkMetadataWritable` and `IChunkMetadataCountable` are standalone capability interfaces in
  Abstractions. Nothing in them refers to `IVectorStore`; callers test `x is IChunkMetadataWritable`.
- `SqliteBm25Index` keeps each chunk in `bm25_docs` with its metadata serialized by
  `MetadataSerializer`. `InMemoryBm25Index` keeps `TextChunk`s in `_docs` under a
  `ReaderWriterLockSlim`.
- `AddRagNet` always registers an `IBm25Index`: `InMemoryBm25Index` by `TryAdd`, replaced by
  `SqliteBm25Index` under `UseSqlitePersistence`.
- `UntaggedChunkStartupCheck` reads `IVectorStore` only. After tagging the store but not the index,
  it reports zero untagged chunks while keyword hits stay untagged.
- The CLI configures no keyword index.

## Decisions

1. **The indexes implement the existing interfaces.** `SqliteBm25Index` and `InMemoryBm25Index`
   implement `IChunkMetadataWritable` and `IChunkMetadataCountable`, with the key, value, filter and
   overwrite semantics those interfaces already state. No new interface: the operator chose this
   over a BM25-specific sibling, because it adds no public API and changes none.
   - SQLite: one transaction reads the rows, matches with `MetadataFilterMatcher.Matches`, and
     rewrites the serialized metadata of each row it changes, so the write is atomic. The count is
     the same read without the write.
   - In memory: under the write lock, each changed chunk is replaced in `_docs` by a copy with the
     new metadata. Postings are untouched, since the text does not change.
2. **One tagging service keeps the copies in step.** A new public `ChunkMetadataTagger`, registered
   by `AddRagNet`, has a count and a set with the interface's arguments. It writes to the registered
   `IVectorStore` and to the registered `IBm25Index`, and returns both counts. The operator chose
   this over leaving the host to call each copy itself, since forgetting the second call is the
   security gap this issue is about.
   - Before writing anything it checks that every registered copy supports the write, and throws
     `NotSupportedException` naming the one that does not, so it never tags one copy and leaves the
     other.
   - The two writes are not one transaction. If the second fails, running the same call again
     completes it: without `overwrite` it fills only chunks still missing the key, and with it an
     equal value is not changed again.
   - `ragnet tag` uses the tagger, so the CLI and library hosts share one path. With no keyword
     index configured, it tags the store alone, as today.
3. **The startup check counts the index too.** When an `IBm25Index` is registered and countable,
   `UntaggedChunkStartupCheck` logs a second entry per key for it, worded like the store's entry and
   naming the index type. An empty in-memory index logs the informational "none" entry.
4. **Docs.** `docs/guide/security.md` and `docs/guide/cli.md` drop the re-ingest note and point to
   the tagger; `docs/guide/extending.md` lists the two indexes as implementers and documents the
   tagger.

## Tests to write first

- Each index: the write fills only chunks without the key and keeps other metadata; with
  `overwrite` it replaces a different value but not an equal one; it applies the filter; the dry run
  predicts what the write then changes; a keyword search filtered on the new value finds the tagged
  chunks; the count counts only chunks without the key and applies the filter. SQLite in the fast
  tier, as its other tests are.
- The tagger: tags store and index together and returns both counts; throws before writing when a
  registered copy is not writable; a repeat after a partial write completes it; with no index
  registered, tags the store alone.
- The startup check: logs a separate entry for a registered countable index.
- `ragnet tag` still passes its existing tests through the tagger.

## Build order

Each step starts with its failing tests.

1. `InMemoryBm25Index` write and count.
2. `SqliteBm25Index` write and count.
3. `ChunkMetadataTagger`, its registration, and `ragnet tag` on it.
4. The startup check's index entry.
5. The docs, then one PR that closes #1166.

## Amendment, 2026-12-05: the store is the source of truth

CodeRabbit's review of the PR showed that decision 2 left copies that already disagreed still
disagreeing. Each copy applied the write's semantics on its own. A chunk tagged `sales` in the store
and untagged in the index ended `sales` in the store and `hr` in the index, so dense and keyword
hits disagreed on who could see it. The operator chose to make the copies consistent, with the
vector store as the source of truth, over documenting the gap or refusing on divergence.

- `ChunkMetadataTagger` writes the store with the arguments' semantics. Then, for every chunk the
  index holds whose store copy matches the filter, it sets the index's value for the key to the
  store's. A value only the index held is replaced. An index chunk the store does not hold is
  left alone.
- It reads the store through the existing `IChunkLookup`, in batches. It reads and writes the index
  through a new optional public interface, `IChunkMetadataSyncable`, in Abstractions:
  `GetChunkMetadataValuesAsync` returns each chunk's value for a key, and
  `SetChunkMetadataValuesAsync` sets a value per chunk. Both bundled indexes implement it. The
  interface is additive, so the change stays non-breaking.
- Before writing either copy, the tagger checks that the store supports `IChunkMetadataWritable`
  and, with an index, `IChunkLookup`, and that the index supports `IChunkMetadataSyncable`. It
  throws `NotSupportedException` naming what is missing.
- The dry run predicts the store's value per chunk from the same rule and counts the index chunks
  whose value would change.
- A repeat after a failed index write completes it: the store has nothing left to change, and the
  index still follows the store.
- From the same review, writes through one tagger run one at a time. The SQLite index also
  serializes its metadata writes from read to publish, so its in-memory copy is updated in commit
  order.

Corrected after the second review, also by CodeRabbit:

- The index follows the store for every chunk it holds, not only for chunks whose store copy matches
  the filter. Selecting by the filter after the store write missed a chunk whose filtered key the
  write had just changed, such as `allowed_roles=sales` overwritten to `hr`, and a repeat could not
  reach it either. The filter now selects only what the store writes. Where the store has no value
  for the key, the index loses it, so `SetChunkMetadataValuesAsync` takes `null` as "remove".
- An index can hold a chunk twice. The tagger compares every entry, and the count is of entries.
- `InMemoryVectorStore.GetChunksAsync` also returns a chunk stored only through
  `StoreSparseAsync`, which its metadata write already changes.
- A `FederatedVectorStore` reports lookup support when any member has it, but the tagger writes to
  every member, so it requires lookup support on every member.

Corrected after the third and fourth reviews: the every-member lookup rule is the public
`IChunkLookup.SupportsLookupOfEveryChunk`, a default interface member, rather than a check on the
outermost type. The operator chose the public member over filing the gap. It defaults to
`SupportsChunkLookup`, except on an `IVectorStoreDecorator`, where it defaults to false, so a decorator
that does not know about it is refused rather than trusted. `FederatedVectorStore` answers it by
asking each member, so a nested federation counts each of its members, and `ResilientVectorStore`
forwards it, so a decorated federation is checked like a bare one. `SupportsChunkLookup` stays
any-member. The member is additive, so the change stays non-breaking.
