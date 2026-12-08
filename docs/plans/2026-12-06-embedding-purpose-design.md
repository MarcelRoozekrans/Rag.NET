# Telling the embedder whether it embeds a query or a document (#888)

**Date:** 2026-12-06 · **Issue:** #888 · **Release:** a 3.x minor ·
**Design choices made by the operator:** 2026-12-06 · **Build approved:** 2026-12-06

## Intent

Rag.NET calls `IEmbeddingGenerator<string, Embedding<float>>.GenerateAsync` without
`EmbeddingGenerationOptions` at every call site, so the embedder cannot tell a search query from a
document being indexed. Asymmetric models expect that distinction. Voyage reads `input_type`,
Cohere `input_type`, Gemini `task_type`, and e5 and bge expect `query: ` and `passage: ` prefixes.
Through any M.E.AI adapter these models work today but retrieve worse than they should. This step
lets a host say how each purpose maps onto its provider, stays on Microsoft.Extensions.AI with no
provider package, and changes nothing for a host that does not opt in. Nothing public is removed
or changed, because breaking changes wait for 4.0.

## Findings it rests on

Checked against main at 3c690b57.

- `EmbeddingGenerationOptions` in M.E.AI.Abstractions 10.11.1 and 11.0.1, the two pinned versions,
  still has only `AdditionalProperties`, `Dimensions`, `ModelId` and `RawRepresentationFactory`.
  There is no first-class purpose field.
- No call site in `src/` passes options. Only the pass-through decorators
  `CostTrackingEmbeddingGenerator`, `ResilientEmbeddingGenerator` and
  `RateLimitedEmbeddingGenerator` forward the caller's options, and `OnnxEmbeddingGenerator` reads
  `Dimensions`.
- The issue lists nine sites, and its line numbers have drifted. The full set on main has 23 calls.
  Those marked *new* are missing from the issue:

  | Site | Text | Purpose |
  | --- | --- | --- |
  | `Rag.NET/Retrieval/QueryVectorResolver.cs:25` | query, or HyDE's `EmbeddingTextOverride` | Query; Document for the override |
  | `Rag.NET/Retrieval/TagRetriever.cs:67` | query | Query |
  | `Rag.NET.GraphRag/GraphChunkSearch.cs:70` | query, or HyDE's override | Query; Document for the override |
  | *new* `Rag.NET.GraphRag/LocalSearch/GraphRagSearch.cs:237` | query, matched against entity chunks | Query |
  | *new* `Rag.NET.Memory/PersistentConversationMemory.cs:140` | recall query | Query |
  | *new* `Rag.NET.QueryTechniques/ContextualCompression/ExtractiveCompressor.cs:61` | query | Query |
  | `Rag.NET/Ingestion/Behaviors/EmbeddingBehavior.cs:109` | chunks, both batching paths | Document |
  | `Rag.NET/Ingestion/Behaviors/TagIngestionBehavior.cs:41` | tag values, matched against queries | Document |
  | `Rag.NET.Raptor/RaptorIngestionBehavior.cs:528` | cluster summaries | Document |
  | *new* `Rag.NET.GraphRag/GraphEntityExtractionBehavior.cs:405` | entity and relationship descriptions | Document |
  | *new* `Rag.NET.GraphRag/CommunityDetectionBehavior.cs:898` | community reports | Document |
  | *new* `Rag.NET/Pipeline/RagPipelineReindexExtensions.cs:333` | re-embedded chunks | Document |
  | *new* `Rag.NET/Pipeline/RagPipelineReindexExtensions.cs:256` | dimension probe | Document |
  | *new* `Rag.NET.Chunking/SemanticChunkingStrategy.cs:60` | sentences compared with sentences | Document |
  | *new* `Rag.NET.QueryTechniques/ContextualCompression/ExtractiveCompressor.cs:100` | chunk sentences | Document |
  | *new* `Rag.NET.Memory/PersistentConversationMemory.cs:110` | stored exchange | Document |
  | *new* `Rag.NET/PostRetrieval/RedundancyFilter.cs:26` | result chunks compared with each other | Document |
  | `Rag.NET/Retrieval/Behaviors/HydeBehavior.cs:108` | hypothetical documents, averaged | Document |
  | `Rag.NET/PostRetrieval/MmrSelector.cs:39` | the query and the candidates, in one batch | Query, then Document |
  | *new* `Rag.NET.Evaluation/EmbeddingDistanceEvaluator.cs:24` and `:25` | answers and reference answers | unchanged |
  | *new* `Rag.NET.Evaluation.Ragas/AnswerRelevanceEvaluator.cs:134` | question and synthetic questions | unchanged |

  `EnsembleBehavior` and `VectorStoreBehavior` reach the embedder only through
  `QueryVectorResolver`. `GraphGlobalSearchBehavior` holds an embedder but does not call it. The
  sparse, token and ONNX `GenerateAsync` methods in the grep are other interfaces.
- `MmrSelector.SelectAsync` and `RedundancyFilter.FilterAsync` are public static helpers.
  `ExtractiveCompressor`, `PersistentConversationMemory` and `SemanticChunkingStrategy` are public
  classes with primary constructors, and `GraphRagSearch` already has two public constructors. A new
  optional parameter on any of them would break binary compatibility, and the pack-validate API
  baselines would catch that.
- `EmbeddingModelIdentity.Resolve` stamps chunks with `EmbeddingVersioningOptions.ModelId` or the
  generator's `"{ProviderName}/{DefaultModelId}"`, and `ReindexStaleAsync` re-embeds chunks whose
  stamp differs. Turning a purpose on changes document vectors without changing that identity.
- `DocsCodeExamplesTests` resolves every C# fence in `docs/` against the surface of the produced
  Rag.NET packages, so a fence that names a third-party adapter type fails pack-validate.
- A web search did not settle which property the tryAGI `VoyageAI` or the `VoyageAI.Sdk` M.E.AI
  adapter reads for `input_type`. Their READMEs mention only `Dimensions`. This is checked against
  their source in build step 6.

## Decisions

1. **An opt-in hook.** `Rag.NET.Abstractions` gains `enum EmbeddingPurpose { Query, Document }` and
   a sealed `EmbeddingPurposeOptions` that holds a profile name and a
   `Func<EmbeddingPurpose, EmbeddingGenerationOptions?>`. Every site in the table, except the
   evaluators, calls the hook for its purpose and passes the result to `GenerateAsync`. With no hook
   registered, the options stay `null` and the call count and batching do not change, so
   behaviour is byte-for-byte unchanged. The operator chose this over always stamping a key into
   `AdditionalProperties`, which would change every call for every user, cache keys included. The
   operator also rejected an ambient `AsyncLocal` purpose.
   - Rag.NET never mutates the instance the hook returns, so a hook may return one cached
     instance per purpose. Concurrent batches share it.
   - A hook that throws fails the call, and the error is classified like a model failure at that
     site. The existing `ModelCallException` wraps already do this.
2. **It reaches the sites through DI, and new overloads.** A builder call,
   `UseEmbeddingPurpose(string profile, Func<EmbeddingPurpose, EmbeddingGenerationOptions?> hook)`,
   registers the options as a singleton. The final name is fixed in the build. Each DI-built
   consumer resolves them optionally: the behaviours by `[Inject(Required = false)]`, and the
   classes that builder extensions construct through those extensions. `MmrSelector.SelectAsync`,
   `RedundancyFilter.FilterAsync` and the public constructors of `ExtractiveCompressor`,
   `PersistentConversationMemory`, `SemanticChunkingStrategy` and `GraphRagSearch` gain overloads
   that take `EmbeddingPurposeOptions?`. The existing signatures stay. One internal helper
   performs the call, so the sites cannot drift apart. The operator chose this over adding the hook
   to every options record, where it could be set inconsistently.
   - Where a class has more than one public constructor and DI activates it, the registration uses
     a factory, so activation is never ambiguous.
3. **HyDE embeds as Document, and MMR splits.** HyDE compares a hypothetical document with stored
   documents, so its averaged batch and the single-text override in `QueryVectorResolver` and
   `GraphChunkSearch` embed as Document. MMR embeds the query as Query and the candidates as
   Document in two calls, but only when a hook is registered. Without one, it keeps the single
   batch. The operator chose this over embedding everything at retrieval time as Query, and over
   one Document batch for MMR.
4. **The evaluators stay unchanged.** `EmbeddingDistanceEvaluator` and `AnswerRelevanceEvaluator`
   compare like with like, so a purpose adds nothing. Leaving them unchanged keeps scores
   comparable with past baselines. Their docs state that they call the embedder without a purpose.
5. **The profile name joins the model identity.** When a hook is registered,
   `EmbeddingModelIdentity.Resolve` appends `#purpose=<profile>` to the identity it resolves, the
   explicit `ModelId` included. With versioning on, `ReindexStaleAsync` then finds chunks embedded
   before the hook, or under another profile. Identities without a hook do not change, so no
   existing stamp goes stale on upgrade. The profile must be non-empty and contain no `#`. The
   operator chose this over a docs-only instruction to change `ModelId` by hand.
6. **A prefix decorator and a preset for e5 and bge.** Rag.NET ships `PrefixEmbeddingGenerator`, a
   `DelegatingEmbeddingGenerator` that takes a query prefix and a document prefix. A preset hook
   puts the purpose under a Rag.NET key in `AdditionalProperties`. The decorator reads that key,
   prepends the matching prefix, and passes on a copy of the options without the key, so the key
   never reaches the provider and the caller's instance is not changed. Without the key it passes
   the call through unchanged. It works for any inner generator, including the bundled
   `OnnxEmbeddingGenerator`. The operator chose this over prefixes in `OnnxEmbeddingOptions`
   alone, which would not cover a remote e5 or bge endpoint.
7. **Docs, with a Voyage example checked at build.** A new guide section explains the hook, the
   profile name and reindexing, the e5 preset, and how a hook maps onto Cohere and Gemini. The
   Voyage example follows the adapter's source: it uses `AdditionalProperties` or
   `RawRepresentationFactory`, depending on what the adapter reads. The adapter registration goes
   in prose, or uses a stand-in declared in the fence, so the fence compiles. If no Voyage adapter
   honours `input_type`, the page says so, and the e5 example takes its place. Any new page is
   listed in `sidebars.ts` and in the Pages table of `docs/index.md`.

Out of scope: a provider-specific package, as the issue states, and a CLI switch. The CLI builds
its embedder from configuration, and a hook is code.

## Tests to write first

- The helper: without options it passes `null` and makes the same calls; with a hook it passes the
  hook's result for the requested purpose and never mutates it.
- Every site in the table, through a recording fake generator: with no hook, `null` options and
  today's call count; with a hook, the purpose the table names. This covers both
  `EmbeddingBehavior` batching paths, HyDE's override and averaged paths, and the reindex probe.
- MMR: without a hook, one batch with the query first; with a hook, a Query call and a Document
  call, and the same selection when the fake returns the same vectors.
- The evaluators: still `null` options with a hook registered.
- The existing overloads of the public helpers and constructors still compile and behave as
  before. The pack-validate API baselines confirm binary compatibility.
- `EmbeddingModelIdentity`: unchanged without a hook; the profile is appended with one, also to
  an explicit `ModelId`; an empty profile or one with `#` is rejected at registration.
  `ReindexStaleAsync` finds chunks stamped before the hook.
- `PrefixEmbeddingGenerator`: prepends the right prefix per purpose; strips the key from a copy and
  leaves the caller's options alone; passes through without the key; keeps the input count and order.
- The DI registration: one hook reaches a behaviour, a builder-constructed class and the identity.
  A class with two constructors still activates.

## Build order

Each step starts with its failing tests.

1. `EmbeddingPurpose`, `EmbeddingPurposeOptions`, the internal call helper and the builder
   registration.
2. The core sites: query resolver, tag retriever and tag ingestion, embedding behaviour, HyDE,
   MMR, redundancy filter, reindex. Overloads for the public helpers.
3. The package sites: GraphRag, Raptor, Memory, QueryTechniques, Chunking. Constructor overloads
   and builder wiring.
4. The profile name in `EmbeddingModelIdentity`.
5. `PrefixEmbeddingGenerator` and the preset hook.
6. Read the Voyage adapters' source, then write the docs and the package README notes. One PR that
   closes #888.

## Amendments during the build

Made on 2026-12-06 and 2026-12-07. The operator chose the two marked *chosen*.

- **The explicit `ReindexStaleAsync` overload** *(chosen)*: a new overload takes
  `EmbeddingPurposeOptions? embeddingPurpose` after `vectorStore`, with every parameter required
  except the token. A second overload with optional parameters would have made a call such as
  `ReindexStaleAsync(store, embedder, vectors, null)` ambiguous. The same rule shaped every other
  overload: the new parameter sits where no existing call can bind it, and the new constructors take
  every parameter as required.
- **Override embedders** *(chosen)*: a `RaptorOptions.SummaryEmbedder` gets the hook, because its
  summaries are searched with query vectors from the main embedder. A
  `SemanticChunkingOptions.ChunkingEmbedder` gets no options: it may be another provider, and its
  vectors never leave the chunker.
- **`GraphGlobalSearchBehavior` needs the hook.** It does not call the embedder itself, but it
  reaches `GraphChunkSearch`, which does. It gained a constructor like the other GraphRAG classes;
  its five-argument constructor keeps no hook.
- **`PrefixEmbeddingGenerator` forwards no options** when the purpose key was all the options held,
  so the inner generator sees the call it saw before the hook. A derived options type is always
  forwarded.
- **Voyage.** Neither Microsoft.Extensions.AI adapter reads a per-call `input_type`. tryAGI
  `VoyageAI` at 7e0d02d151bf reads only `ModelId` and `Dimensions`. `VoyageAI.Microsoft.Extensions.AI`
  at ac1fb6cc1983 sets `InputType` per generator instance, defaulting to `Document`. As decision 7
  says, the guide states this and the e5 example takes the Voyage example's place.
- **Prefixes and provider values** were checked against their primary sources: the e5 and bge v1.5
  model cards, and the Cohere, Gemini and Voyage API references.
- **First review round.** `MmrSelector.SelectAsync` and `RedundancyFilter.FilterAsync` take
  `embeddingPurpose` before the embedder: after it, the existing call
  `SelectAsync(query, candidates, embedder, default, 1, default)` bound to the new overload and
  swapped `topK` and `lambda`. The embedding cache keys on the purpose and the profile when a hook
  is registered, so a query and a HyDE override of the same text no longer share an entry; without
  a hook the key is unchanged. *Chosen:* with a hook registered, `EmbeddingBehavior` fails a
  document with precomputed vectors, from late chunking or a parser, since they cannot carry the
  purpose and would be stamped as if they did. *Chosen:* the guide states that GraphRAG's chunk
  store is not re-embedded by `ReindexStaleAsync`; stamping and re-indexing it is #1189.
  The guide's prefix table separates the e5 instruct models, which take a task instruction on
  queries and no prefix on documents.
- **Second review round.** Purposed embedding-cache keys take their own `rag:embed:purpose:`
  prefix, since a legacy key for the literal text `<profile>#<purpose>#<text>` hashed the same.
  The precomputed-vector check runs first in `ChunkingBehavior`, before the tag and parent-chunk
  behaviours write anything, and again in `EmbeddingBehavior` for chunks a custom behaviour adds
  in between. `OverwriteBehavior`'s up-front delete still runs before it, by its own design.
- **Third review round.** Two docs findings. The guide explains how a delegating generator for
  the Voyage adapter learns the purpose: through the key the preset hook sets, removed before
  forwarding. A separate RAPTOR summary embedder gets the hook too, so with the prefix preset it
  needs its own `PrefixEmbeddingGenerator`.
- **Fourth review round.** The preset hook returns the same options whatever the prefixes are, so
  a new `documentPrefix` alone left the stamped identity unchanged and `ReindexStaleAsync` kept
  the old vectors. The guide and the doc comments on `EmbeddingPurposeOptions` and
  `UseEmbeddingPurpose` now say to change the profile whenever documents would embed
  differently, prefixes included.
