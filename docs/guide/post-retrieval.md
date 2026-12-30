---
id: post-retrieval
title: Post-Retrieval
sidebar_position: 5
---

# Post-Retrieval

After the vector store returns a ranked list of chunks, optional post-processors can improve the quality of what the LLM receives. Each has a per-call setting on `RetrievalOptions`. In the default chain they run in this order: cross-encoder reranking, parent documents, the redundancy filter, MMR, time weighting by rank, the context budget and Lost-in-the-Middle reordering. See [Execution order](#execution-order).

## Lost-in-the-Middle reordering

LLMs attend unevenly to their context window. Research by Liu et al. (2023, ["Lost in the Middle"](https://arxiv.org/abs/2307.03172)) found that models consistently perform better when the most relevant information appears at the beginning or end of the context, not in the middle. When `UseLostInTheMiddleReordering = true`, Rag.NET reorders the retrieved chunks so that the highest-scoring ones are placed at the extremes of the list.

### How it works

The reorderer expects a list sorted by descending relevance (best first — which is the default output of `RetrieveAsync`). It interleaves chunks from the sorted list into a new order using an outside-in pattern:

```
Input (rank 1 = best):  [1, 2, 3, 4, 5, 6]
Output (positions):      [1, 3, 5, 6, 4, 2]
```

```mermaid
flowchart LR
    subgraph Input["Input — sorted by relevance (best first)"]
        R1["Rank 1"] --- R2["Rank 2"] --- R3["Rank 3"] --- R4["Rank 4"] --- R5["Rank 5"] --- R6["Rank 6"]
    end
    subgraph Output["Output — outside-in placement"]
        P0["Pos 0<br>Rank 1"] --- P1["Pos 1<br>Rank 3"] --- P2["Pos 2<br>Rank 5"] --- P3["Pos 3<br>Rank 6"] --- P4["Pos 4<br>Rank 4"] --- P5["Pos 5<br>Rank 2"]
    end
    Input --> Output
```

Even-indexed input items (0, 2, 4, ...) fill from the left; odd-indexed items (1, 3, 5, ...) fill from the right. The result places rank-1 at position 0, rank-3 at position 1, rank-5 at position 2, rank-6 at position 3, rank-4 at position 4, rank-2 at position 5.

The `Score` values on the returned `SearchResult` objects are unchanged. Only the list ordering is modified.

### Usage

```csharp
// On RetrieveAsync
var results = await pipeline.RetrieveAsync("query", new RetrievalOptions
{
    TopK                         = 10,
    UseLostInTheMiddleReordering = true,
});

// On AskAsync / AskStreamingAsync
var response = await pipeline.AskAsync("question", new RagOptions
{
    TopK                         = 10,
    UseLostInTheMiddleReordering = true,
});
```

### When to use it

Enable it when `TopK >= 5` and the LLM is receiving a long context window of retrieved passages. For very small `TopK` values (2–3), the benefit is minimal. It has no computational cost beyond an array allocation — there is no additional API call.

### API reference

```csharp
public static class LostInTheMiddleReorderer
{
    public static IReadOnlyList<SearchResult> Reorder(IReadOnlyList<SearchResult> results);
}
```

Input must be sorted in descending relevance order. Unsorted input produces meaningless output with no error.

## Redundancy filter

Redundant retrieved chunks waste context window space. When multiple chunks contain near-identical content (e.g., the same paragraph duplicated across documents, or overlapping chunks from the same source), sending all of them to the LLM dilutes the effective context. The redundancy filter removes near-duplicates before the context is assembled.

### How it works

```mermaid
flowchart TD
    A["Ranked chunks"] --> B["Re-embed all chunks<br>(single batch call)"]
    B --> C["Iterate chunks in relevance order"]
    C --> D{Cosine similarity to any<br>accepted chunk >= threshold?}
    D -- yes --> E["Drop chunk"]
    D -- no --> F["Accept chunk"]
    E --> G{More chunks?}
    F --> G
    G -- yes --> C
    G -- no --> H["Return accepted list<br>(order preserved)"]
```

1. The texts of all chunks the filter receives are re-embedded in a single batch call to `IEmbeddingGenerator`.
2. The filter iterates through the chunks in the order it receives them, best first. Each chunk is accepted if its cosine similarity to every previously accepted chunk is below `RedundancyThreshold`.
3. The accepted list is returned. Order is preserved.

This is a greedy maximal independent set algorithm: earlier (higher-ranked) chunks take priority. A chunk is dropped only if it is similar to an already-accepted chunk, not if it is similar to another dropped chunk.

### Usage

```csharp
var results = await pipeline.RetrieveAsync("query", new RetrievalOptions
{
    TopK                = 10,
    UseRedundancyFilter = true,
    RedundancyThreshold = 0.95f,   // default — drop chunks with >95% cosine similarity
});

// Also on AskAsync / AskStreamingAsync
var response = await pipeline.AskAsync("question", new RagOptions
{
    TopK                = 10,
    UseRedundancyFilter = true,
    RedundancyThreshold = 0.90f,   // lower = more aggressive deduplication
});
```

### Threshold guidance

| Threshold | Effect |
|-----------|--------|
| `0.99` | Only removes near-exact copies |
| `0.95` (default) | Removes chunks with virtually identical content; safe for most corpora |
| `0.90` | Removes substantially similar chunks; useful for corpora with heavy reformatting or paraphrasing |
| `0.85` | Aggressive; can drop genuinely different chunks that discuss the same concept |

### Cost

The re-embedding call dominates the cost. For a batch of 10 chunks, expect 10–50 ms depending on your embedding provider. The cosine similarity loop is O(accepted × candidates) — quadratic in `TopK` — but is CPU-only and typically under 1 ms for `TopK <= 20`.

See [benchmarks](../reference/benchmarks.md#redundancy-filter) for measured values.

### API reference

```csharp
public static class RedundancyFilter
{
    public static async Task<IReadOnlyList<SearchResult>> FilterAsync(
        IReadOnlyList<SearchResult> results,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        float threshold,
        CancellationToken cancellationToken = default);
}
```

`FilterAsync` is called internally by `RagPipeline.RetrieveAsync`. You can call it directly if you are composing your own retrieval pipeline outside of `IRagPipeline`.

## Maximal Marginal Relevance (MMR)

MMR selects results that are both relevant to the query and maximally different from each other. Where the redundancy filter simply drops near-duplicates, MMR actively re-ranks candidates using a combined score that balances relevance against inter-result diversity, and is query-aware.

### Enabling

There is nothing to register. `MmrBehavior` is unconditionally part of the default retrieval pipeline and gates on the per-call flag alone, so MMR is enabled entirely from `RetrievalOptions`. An `IEmbeddingGenerator` must be registered — no `IChatClient` required.

```csharp
services.AddRagNet();

var results = await pipeline.RetrieveAsync("query", new RetrievalOptions { UseMmr = true });
```

> Removed in this milestone: a `UseMmr()` builder method existed but registered a marker no code ever read, so it never gated anything. Delete the call — `UseMmr = true` alone has always been what activates MMR.

### How it works

MMR over-fetches candidates (default `MmrCandidateCount = TopK × 3`), then greedily selects `TopK` results using:

```
score(d) = λ · sim(d, query) – (1–λ) · max_{s∈S} sim(d, s)
```

Where:
- `sim(d, query)` — cosine similarity between chunk `d` and the query
- `max_{s∈S} sim(d, s)` — maximum cosine similarity between `d` and any already-selected chunk
- `λ` (`MmrLambda`) — controls the relevance/diversity trade-off; `1.0` = pure relevance, `0.0` = pure diversity

```mermaid
flowchart TD
    INNER["Inner retriever<br>fetches MmrCandidateCount results"]
    EMBED["Embed query + all candidates<br>(single batch call)"]
    MMR["MmrSelector<br>greedy selection — TopK iterations"]
    OUT["TopK diverse, relevant results"]

    INNER --> EMBED --> MMR --> OUT

    style MMR fill:#e8f4fd,stroke:#4a90d9
```

If embedding fails, the pipeline logs a warning and returns the first `TopK` candidates in the order it received them.

MMR selects by embedding similarity alone, not by the order of the candidates. With a reranker registered, the reranker decides which candidates MMR sees, and MMR decides the order of the results.

### Usage

```csharp
var results = await pipeline.RetrieveAsync("query", new RetrievalOptions
{
    TopK              = 5,
    UseMmr            = true,
    MmrLambda         = 0.5f,   // default — balanced relevance and diversity
    MmrCandidateCount = 20,     // default: TopK * 3
});
```

### Lambda guidance

| `MmrLambda` | Effect |
|-------------|--------|
| `1.0` | Pure relevance — equivalent to returning the top-scoring candidates |
| `0.7` | Slightly diversified — good for homogeneous corpora |
| `0.5` | (default) — balanced trade-off, works well for most use cases |
| `0.3` | Diversity-heavy — maximises variety at the cost of some relevance |
| `0.0` | Pure diversity — may return less relevant but maximally distinct results |

> **Note:** `MmrLambda` must be between `0.0` and `1.0` inclusive. Values outside this range throw `ArgumentOutOfRangeException`.

### MMR vs Redundancy Filter

|  | Redundancy Filter | MMR |
|--|-------------------|-----|
| **Goal** | Remove near-duplicates | Select diverse, relevant results |
| **Scoring** | Binary (keep / drop) | Continuous MMR score |
| **Query-aware** | No | Yes — relevance to query is part of the score |
| **Cost** | One batch embed | Two embed calls (query + chunks) |

They can be used together. The redundancy filter runs before MMR in the behavior chain — MMR then selects the diverse subset from the already-deduplicated candidates.

### Disabling per call

`UseMmr` is opt-in — the behavior is active only when the call explicitly sets `UseMmr = true`. This differs from other features (HyDE, reranking, multi-query) which default to `true` and require explicit opt-out — though those also need their seam registered, whereas MMR needs nothing beyond the flag.

### API reference

```csharp
public static class MmrSelector
{
    public static async Task<IReadOnlyList<SearchResult>> SelectAsync(
        string query,
        IReadOnlyList<SearchResult> candidates,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        int topK,
        float lambda = 0.5f,
        CancellationToken cancellationToken = default);
}
```

`SelectAsync` is what `MmrBehavior` runs. You can call it directly if you are composing your own retrieval pipeline outside of `IRagPipeline`.

## Execution order

Each step receives what the step before it returns, so a later step has the last word. In the default chain the order is:

```mermaid
flowchart TD
    VS["Vector store search<br>(dense or hybrid)"]
    RERANK["RerankingBehavior<br>rescores the candidates"]
    PARENT["ParentDocumentRetrievalBehavior<br>replaces children by their parents"]
    REDUN["RedundancyFilterBehavior<br>removes near-duplicate chunks"]
    MMR["MmrBehavior<br>diverse + relevant selection"]
    TIME["TimeWeightingBehavior<br>weighs the ranking by age"]
    BUDGET["ContextBudgetBehavior<br>drops chunks past MaxContextTokens"]
    LITM["LostInTheMiddleBehavior<br>outside-in placement"]
    OUT["Final IReadOnlyList&lt;SearchResult&gt;"]

    VS --> RERANK --> PARENT --> REDUN --> MMR --> TIME --> BUDGET --> LITM --> OUT

    style RERANK fill:#e8f4fd,stroke:#4a90d9
    style PARENT fill:#e8f4fd,stroke:#4a90d9
    style REDUN fill:#e8f4fd,stroke:#4a90d9
    style MMR fill:#e8f4fd,stroke:#4a90d9
    style TIME fill:#e8f4fd,stroke:#4a90d9
    style BUDGET fill:#e8f4fd,stroke:#4a90d9
    style LITM fill:#e8f4fd,stroke:#4a90d9
```

1. **Cross-encoder reranking** scores each (query, passage) pair and orders the candidates by that score. Only active when an `IReranker` is registered, for example with `UseReranking<T>()`, `UseOnnxReranking()` or `UseCohereReranking()`.
2. **Parent documents** replace each child chunk by its parent. The list keeps the order it arrives in: a parent takes the place, the `Score` and the `RelevanceScore` of its first child. Only active after `UseParentDocumentRetrieval()`.
3. **Redundancy filter** drops a chunk that is nearly the same as a higher-ranked one, and keeps the order. Opt-in with `UseRedundancyFilter = true`.
4. **MMR** selects `TopK` diverse, query-relevant results and orders them itself. Opt-in with `UseMmr = true`.
5. **Time weighting by rank** moves recent results up and returns the best `TopK`. Only active with `TimeWeightingHalfLife` on the call, or after `UseTimeWeighting` with `Mode = TimeWeightingMode.Rank`. [`Score` mode](retrieval.md#rank-and-score) is not a step in this chain; it runs after it.
6. **Context budget** drops chunks that do not fit in `MaxContextTokens`, starting from the best-ranked chunk and keeping each one that fits.
7. **Lost-in-the-Middle reordering** places the highest-ranked chunks at the context extremes. Opt-in with `UseLostInTheMiddleReordering = true`.

A step that has to choose from more results than `TopK` asks the steps before it for more: reranking, parent documents and MMR each ask for three times the `TopK` they are given by default. With several of them on, the store search therefore fetches a multiple of that. [Time weighting by rank](retrieval.md#rank-and-score) chooses from what MMR or the reranker looks at anyway, and asks for `CandidateCount` results, by default three times `TopK`, when neither is on.

**`Score` is not the ranking.** It is the number the chunk was found with, and reranking does not change it. After a reranker the scores are usually not in descending order, so do not sort the results by `Score`. What the reranker said is in [`RelevanceScore`](retrieval.md#reading-the-relevance), and MMR and time weighting by rank can reorder that too. [What the order of the returned list means](retrieval.md#searchresult) lists the features that order it after this chain.

The full chain, with the steps before the search, is in [Architecture](architecture.md#retrieval-behavior-chain).
