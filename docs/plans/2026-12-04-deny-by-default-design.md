# Deny-by-default for untagged chunks, the 3.x step (#1068)

**Date:** 2026-12-04 · **Issue:** #1068, with #1071 in view · **Release:** a 3.x minor; the default
flips in 4.0.0, tracked by #1157 · **Approved by the operator:** 2026-12-04

## Intent

`UseRbac()` lets a chunk without `allowed_roles` through for every caller, and `UseTrustLevelGuard`
treats a chunk without `trust_level` as `internal`. Both fail open on an untagged corpus. This step
adds an opt-in that makes both fail closed, and a startup count that tells an operator how many
stored chunks that would hide, before 4.0 makes deny the default. No public API is removed or
changed.

## Findings it rests on

Checked against the branch at c8facfad.

- `RbacRetrievalGuard` and `TrustLevelRetrievalGuard` read `ReservedMetadataKeys.AllowedRoles` and
  `ReservedMetadataKeys.TrustLevel` from each retrieved chunk. `UseRbac` has no options;
  `UseTrustLevelGuard` takes `Action<TrustLevelGuardOptions>`.
- `IVectorStore` has no way to count or list chunks by metadata. Optional capabilities sit next to
  it in `Rag.NET.Abstractions` and are probed on the registered instance: `IChunkLookup`,
  `ICollectionManageable`, `IHybridSearchable`. `IChunkLookup` carries a `SupportsChunkLookup`
  default member so that a decorator can implement the interface and still report what its inner
  store can do; `ResilientVectorStore` and `FederatedVectorStore` forward it.
- `Rag.NET.Security` references only the logging and AI abstractions; nothing in it runs at host
  start.
- #1071 asks for the metadata-update capability on "at least the PostgreSQL and SQLite stores". No
  SQLite `IVectorStore` exists: `Rag.NET.Storage.Sqlite` holds the BM25 index, the document, parent
  chunk, content hash, cost and version stores. The stores are pgvector, the in-memory store and
  six network stores.

## Decisions

1. **A shared enum.** `UntaggedChunks { Allow, Deny }` in `Rag.NET.Security`.
   - A new `RbacOptions` with `UntaggedChunks? Untagged`, and a new overload
     `UseRbac(Action<RbacOptions> configure)`. The parameterless `UseRbac()` stays. With `Deny`, a
     chunk without `allowed_roles` is returned to no caller.
   - `TrustLevelGuardOptions.Untagged`, the same nullable type. With `Deny`, a chunk without
     `trust_level` is treated as `untrusted`, the least trusted level, so `DropUntrusted` decides
     whether it is dropped.
   - `null` means not chosen and behaves as `Allow` in 3.x. 4.0 changes only what `null` means:
     deny. An explicit `Allow` is the opt-out that survives 4.0.
2. **A count capability, `IChunkMetadataCountable`,** in `Rag.NET.Abstractions`, beside
   `IChunkLookup` and shaped like it:
   - `bool SupportsMetadataCount => true;` for decorators to override;
   - `Task<long> CountChunksMissingKeyAsync(string key, IDictionary<string, MetadataValue>? filter,
     CancellationToken)`, counting chunks that lack `key` and match `filter` with the semantics of
     `MetadataFilterMatcher.Matches`.
   The filter is unused by #1068 and is there for #1071: its update capability takes the same key
   and filter, and its dry run is this count.
3. **Which stores implement it here:** `InMemoryVectorStore`, `PgVectorStore` with one `COUNT` over
   the JSONB metadata, and the forwarding decorators `ResilientVectorStore` and
   `FederatedVectorStore`. The federated store supports the count only when every member does, and
   sums them; a partial sum would understate. The other six stores get a follow-up issue.
4. **The startup check is a background hosted service** in `Rag.NET.Security`, which gains a
   reference to `Microsoft.Extensions.Hosting.Abstractions`.
   - `UseRbac` and `UseTrustLevelGuard` register the key to check unless `Untagged` is an explicit
     `Allow`, and add one hosted service for all keys.
   - The service starts the count without delaying host start, logs one entry per key, and is
     cancelled by `StopAsync`. A failing count logs a warning and never throws; the application
     always starts.
   - A hostless console app gets no check, which the guide says.
5. **What the check logs, per key.**
   - `Deny`, count above zero: a warning with the count, saying those chunks are now denied to every
     caller, or treated as untrusted.
   - Not chosen, count above zero: a warning with the count, saying they pass today, that 4.0 denies
     them, and that setting `Untagged` silences the warning. This is the visible switch-over that the
     4.0 design record asks of every 3.x step; the operator chose to count here too.
   - Count zero: information.
   - The store lacks the capability: a warning naming the store type, seen through
     `IVectorStoreDecorator`, and that no count is available.
6. **`RbacRetrievalGuard` gets a constructor** `(ICallerContext, ILogger<RbacRetrievalGuard>?,
   RbacOptions)`, options last and required, so an existing `new RbacRetrievalGuard(context, null)`
   still binds to the old constructor without ambiguity.
7. **Docs.** `docs/guide/security.md`: the option, the startup warning, the hostless case, and that
   4.0 makes deny the default. The 4.0 design record's table names what `null` will mean. #1071's
   body is corrected about SQLite when it starts.

## Tests to write first

- RBAC with `Deny`: an untagged chunk is dropped for a caller with roles and for an anonymous
  caller; tagged chunks behave as before. Without options and with `Allow`, untagged passes.
- Trust guard with `Deny`: an untagged chunk is dropped with `DropUntrusted` on and kept with it
  off; unset leaves it as `internal`.
- `UseRbac(o => o.Untagged = Deny)` resolves a guard that denies; `UseRbac()` resolves one that
  does not.
- In-memory and pgvector counts: chunks missing the key, with and without a filter; an empty
  store counts zero. pgvector is a Docker-tier test.
- Resilient and federated forwarding: supports and sums only when every inner store supports.
- The hosted service: the warning per key with the count for `Deny` and for unset, nothing
  registered for explicit `Allow`, information at zero, the unsupported-store warning with the
  inner type name, a throwing store logs and does not fault `StartAsync`, `StopAsync` cancels a
  running count.

## Build order

Each step starts with its failing tests.

1. `UntaggedChunks`, `RbacOptions`, the guard constructor and the `UseRbac` overload.
2. `TrustLevelGuardOptions.Untagged` in the trust guard.
3. `IChunkMetadataCountable` and the in-memory store.
4. The resilient and federated forwarding.
5. pgvector.
6. The hosted service and its registration from both `Use*` calls.
7. The guide, the 4.0 design record and the follow-up issue for the six other stores.
