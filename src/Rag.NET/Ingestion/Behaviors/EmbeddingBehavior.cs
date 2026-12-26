using System.Diagnostics;
using Microsoft.Extensions.AI;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;
using ZeroAlloc.Inject;

namespace Rag.NET.Ingestion.Behaviors;

[Singleton(As = typeof(EmbeddingBehavior))]
public sealed class EmbeddingBehavior : IIngestionBehavior
{
    /// <summary>Fallback when the caller supplied no <see cref="IngestionContext.Options"/>.</summary>
    private static readonly IngestionOptions DefaultOptions = new();

    [Inject] public IEmbeddingGenerator<string, Embedding<float>> Embedder { get; set; } = null!;
    /// <summary>Turns the purpose of each embedding call into options; none when not registered (#888).</summary>
    [Inject(Required = false)] public EmbeddingPurposeOptions? EmbeddingPurposeOptions { get; set; }

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx, CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        var pendingIndices = new List<int>();
        var texts = new List<string>();
        for (var i = 0; i < ctx.Chunks.Count; i++)
        {
            // Empty embeddings are treated as absent (see TextChunk.Embedding remarks).
            if (ctx.Chunks[i].Embedding is not { IsEmpty: false })
            {
                pendingIndices.Add(i);
                texts.Add(ctx.Chunks[i].Text);
            }
        }

        var precomputedCount = ctx.Chunks.Count - pendingIndices.Count;
        RejectPrecomputedUnderAHook(ctx, EmbeddingPurposeOptions);
        var options = ctx.Options ?? DefaultOptions;
        // The <= comparison (rather than pure ceiling division) also guards against
        // int overflow when EmbedBatchSize is set near int.MaxValue.
        var batchCount = texts.Count == 0
            ? 0
            : texts.Count <= options.EmbedBatchSize
                ? 1
                : (texts.Count + options.EmbedBatchSize - 1) / options.EmbedBatchSize;

        using var activity = RagTelemetry.ActivitySource.StartActivity("ragnet.embed");
        activity?.SetRagNetTag("ragnet.document.id", ctx.Metadata.DocumentId.Value);
        activity?.SetRagNetTag("ragnet.chunk.count", ctx.Chunks.Count);
        activity?.SetRagNetTag("ragnet.chunk.precomputed", precomputedCount);
        activity?.SetRagNetTag("ragnet.embed.batches", batchCount);

        ReadOnlyMemory<float>[]? pendingVectors = null;
        if (texts.Count > 0)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                pendingVectors = batchCount == 1
                    ? await EmbedSingleBatchAsync(ctx, texts, ct).ConfigureAwait(false)
                    : await EmbedBatchedAsync(ctx, texts, options, batchCount, ct).ConfigureAwait(false);
            }
            finally
            {
                sw.Stop();
                RagTelemetry.EmbedDuration.Record(sw.Elapsed.TotalMilliseconds);
            }
        }

        AssembleEmbeddedChunks(ctx, pendingIndices, pendingVectors);

        ctx.Progress?.Report(new()
        {
            Stage = IngestionProgressStage.Embedding,
            DocumentId = ctx.Metadata.DocumentId,
            Current = ctx.EmbeddedChunks.Count,
            Total = ctx.EmbeddedChunks.Count,
            Message = $"Embedded {pendingIndices.Count} chunks ({precomputedCount} precomputed)",
        });

        return await next(ctx, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses a document with precomputed vectors while a purpose hook is registered (#888).
    /// <see cref="ChunkingBehavior"/> runs it before any behaviour writes; this behaviour runs it
    /// again for chunks a custom behaviour adds in between.
    /// </summary>
    /// <remarks>
    /// A precomputed vector, from late chunking or a parser, was made without the hook, yet the
    /// document would be stamped with the hook's profile and read as fresh by
    /// <c>ReindexStaleAsync</c>. Refusing it beats storing a mismatch nothing can detect later.
    /// </remarks>
    internal static void RejectPrecomputedUnderAHook(IngestionContext ctx, EmbeddingPurposeOptions? purposes)
    {
        if (purposes is null)
            return;

        var precomputedCount = ctx.Chunks.Count(c => c.Embedding is { IsEmpty: false });
        if (precomputedCount == 0)
            return;

        throw new InvalidOperationException(
            $"Document '{ctx.Metadata.DocumentId.Value}' has {precomputedCount} chunk(s) with a precomputed " +
            $"embedding, which cannot carry the embedding purpose of profile '{purposes.Profile}'. Late chunking " +
            "and parsers that set TextChunk.Embedding cannot be combined with UseEmbeddingPurpose.");
    }

    /// <summary>
    /// Calls the embedder once and checks it returned one vector per text, classifying any failure
    /// as a model failure (#930).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this, a rate-limited or failing embedder reached <c>PipelineIngestor</c>'s catch-all
    /// and was reported as <see cref="RagError.StorageFailed"/>, sending an operator to a vector
    /// store that had not been asked to do anything.
    /// </para>
    /// <para>
    /// The order of the catches is the contract <see cref="ModelCallException"/> documents.
    /// The caller's cancellation and a <see cref="CallRefusedException"/> — a blown budget, a cache
    /// that refuses a miss — pass through untouched: neither is a model failure. A cancellation the
    /// caller did not ask for, such as an <c>HttpClient</c> timeout, is the provider failing, so it
    /// is translated rather than allowed to end an ingestion run as if the caller had cancelled. An
    /// embedder that already threw <see cref="ModelCallException"/> is not wrapped twice. A wrong
    /// vector count is inside the wrap on purpose: the generator answered, and answered wrongly.
    /// </para>
    /// </remarks>
    /// <param name="texts">The texts to embed.</param>
    /// <param name="where">Where this call sits, for messages; starts with a space.</param>
    /// <param name="ct">The caller's token.</param>
    private async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        List<string> texts, string where, CancellationToken ct)
    {
        try
        {
            var generated = await Embedder.EmbedAsync(texts, EmbeddingPurpose.Document, EmbeddingPurposeOptions, ct)
                .ConfigureAwait(false);
            if (generated.Count != texts.Count)
            {
                throw new InvalidOperationException(
                    $"Embedding generator returned {generated.Count} embeddings for {texts.Count} inputs{where}.");
            }

            return generated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (CallRefusedException) { throw; }
        catch (ModelCallException) { throw; }
        catch (Exception ex)
        {
            throw new ModelCallException($"The embedding model failed{where}.", ex);
        }
    }

    /// <summary>
    /// The pre-batching fast path: all pending texts embed in one generator call.
    /// Documents at or below <see cref="IngestionOptions.EmbedBatchSize"/> pending
    /// chunks always take this path, preserving the original single-call semantics.
    /// </summary>
    private async Task<ReadOnlyMemory<float>[]> EmbedSingleBatchAsync(
        IngestionContext ctx, List<string> texts, CancellationToken ct)
    {
        var generated = await GenerateAsync(
            texts, $" (document '{ctx.Metadata.DocumentId.Value}')", ct).ConfigureAwait(false);

        var vectors = new ReadOnlyMemory<float>[texts.Count];
        for (var i = 0; i < texts.Count; i++)
        {
            vectors[i] = generated[i].Vector;
        }

        return vectors;
    }

    /// <summary>
    /// Slices the pending texts into batches of <see cref="IngestionOptions.EmbedBatchSize"/>
    /// and embeds them concurrently, bounded by
    /// <see cref="IngestionOptions.MaxConcurrentEmbeddingBatches"/>.
    /// </summary>
    private async Task<ReadOnlyMemory<float>[]> EmbedBatchedAsync(
        IngestionContext ctx, List<string> texts, IngestionOptions options, int batchCount, CancellationToken ct)
    {
        var vectors = new ReadOnlyMemory<float>[texts.Count];
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = options.MaxConcurrentEmbeddingBatches,
            CancellationToken = ct,
        };

        await Parallel.ForEachAsync(Enumerable.Range(0, batchCount), parallelOptions, async (batch, token) =>
        {
            var start = batch * options.EmbedBatchSize;
            var batchTexts = texts.GetRange(start, Math.Min(options.EmbedBatchSize, texts.Count - start));
            var generated = await GenerateAsync(
                batchTexts,
                $" in batch {batch + 1}/{batchCount} (document '{ctx.Metadata.DocumentId.Value}')",
                token).ConfigureAwait(false);

            // Thread safety: each batch writes only its own disjoint index range
            // [start, start + batchTexts.Count) of the shared array — no two batches
            // ever touch the same slot, so no locking is needed.
            for (var i = 0; i < generated.Count; i++)
            {
                vectors[start + i] = generated[i].Vector;
            }
        }).ConfigureAwait(false);

        return vectors;
    }

    private static void AssembleEmbeddedChunks(
        IngestionContext ctx,
        List<int> pendingIndices,
        ReadOnlyMemory<float>[]? pendingVectors)
    {
        var byIndex = new ReadOnlyMemory<float>[ctx.Chunks.Count];
        for (var i = 0; i < ctx.Chunks.Count; i++)
        {
            if (ctx.Chunks[i].Embedding is { IsEmpty: false } pre)
            {
                byIndex[i] = pre;
            }
        }

        for (var p = 0; p < pendingIndices.Count; p++)
        {
            byIndex[pendingIndices[p]] = pendingVectors![p];
        }

        for (var i = 0; i < ctx.Chunks.Count; i++)
        {
            ctx.EmbeddedChunks.Add(new EmbeddedChunk { Chunk = ctx.Chunks[i], Embedding = byIndex[i] });
        }
    }
}
