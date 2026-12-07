using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Ingestion;
using Rag.NET.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Pipeline;

/// <summary>
/// Extension methods that re-embed documents whose stored vectors were produced by a
/// different embedding model (or dimension) than the currently configured one.
/// </summary>
public static class RagPipelineReindexExtensions
{
    /// <summary>Constant probe text used to learn the current model's vector dimension.</summary>
    private const string DimensionProbeText = "ragnet dimension probe";

    /// <summary>
    /// Re-indexes every document whose embedding version stamp differs from the current
    /// model identity or vector dimension. Stale documents are re-embedded from the chunk
    /// text stored by <paramref name="dataManager"/> (chunks are reused verbatim — no
    /// re-parse or re-chunk) and re-stored via <paramref name="vectorStore"/> (which
    /// replaces by <c>(DocumentId, ChunkIndex)</c>), then re-stamped. Without a data
    /// manager, stale documents are only reported (<see cref="ReindexResult.ReportedStale"/>).
    /// Documents with no stamp, ingested before versioning was on, are listed in
    /// <see cref="ReindexResult.Unstamped"/>, or re-indexed when
    /// <see cref="EmbeddingVersioningOptions.IncludeUnstamped"/> is set; both need a data manager.
    /// A stamped document whose stamp is gone by the time the run takes its lock was deleted during
    /// the run. When its chunks are gone too, it lands in <see cref="ReindexResult.Failed"/> as any
    /// document without chunks does; when its chunks survive, it is skipped and left out of the
    /// result, so the run does not restore it. That check needs the ingestor to share
    /// <paramref name="versionStore"/>; a document with no stamp has nothing to check.
    /// Per-document failures are collected in <see cref="ReindexResult.Failed"/> and the
    /// loop continues. When <paramref name="sparseGenerator"/> is supplied and the store is
    /// <see cref="ISparseSearchable"/>, sparse vectors are regenerated too (a sparse
    /// failure is logged; dense re-indexing still counts as success).
    /// </summary>
    /// <remarks>
    /// Dimension staleness is detected against the current model's actual output dimension,
    /// learned by embedding one constant probe text — this costs a single embedding call per
    /// run, and only when at least one stamp matches the current model id.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The current embedding model identity is unresolvable (no
    /// <see cref="EmbeddingGeneratorMetadata"/> with a model id and no
    /// <see cref="EmbeddingVersioningOptions.ModelId"/> override).
    /// </exception>
    public static Task<ReindexResult> ReindexStaleAsync(
        this IRagPipeline pipeline,
        IEmbeddingVersionStore versionStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IVectorStore vectorStore,
        IRagDataManager? dataManager = null,
        EmbeddingVersioningOptions? options = null,
        IngestionOptions? ingestionOptions = null,
        ISparseEmbeddingGenerator? sparseGenerator = null,
        ILogger? logger = null,
        CancellationToken cancellationToken = default) =>
        pipeline.ReindexStaleAsync(
            versionStore, embedder, vectorStore, embeddingPurpose: null, dataManager, options, ingestionOptions,
            sparseGenerator, logger, cancellationToken);

    /// <summary>
    /// Re-indexes every document whose embedding version stamp differs from the current model
    /// identity or vector dimension, as the overload without <paramref name="embeddingPurpose"/>
    /// does, and embeds the chunks and the dimension probe as <see cref="EmbeddingPurpose.Document"/>
    /// through <paramref name="embeddingPurpose"/> (#888).
    /// </summary>
    /// <remarks>
    /// Every parameter is required so that no existing call becomes ambiguous; the overload without
    /// <paramref name="embeddingPurpose"/> keeps its optional parameters.
    /// </remarks>
    /// <param name="pipeline">The pipeline being re-indexed.</param>
    /// <param name="versionStore">The embedding version stamps.</param>
    /// <param name="embedder">The current dense embedding generator.</param>
    /// <param name="vectorStore">The store the re-embedded chunks go to.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="dataManager">Reads the stored chunk text; without it stale documents are only reported.</param>
    /// <param name="options">The versioning options, if any.</param>
    /// <param name="ingestionOptions">Sets the re-embedding batch size, if any.</param>
    /// <param name="sparseGenerator">Regenerates sparse vectors, if any.</param>
    /// <param name="logger">The logger, if any.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <exception cref="InvalidOperationException">
    /// The current embedding model identity is unresolvable (no
    /// <see cref="EmbeddingGeneratorMetadata"/> with a model id and no
    /// <see cref="EmbeddingVersioningOptions.ModelId"/> override).
    /// </exception>
    public static async Task<ReindexResult> ReindexStaleAsync(
        this IRagPipeline pipeline,
        IEmbeddingVersionStore versionStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IVectorStore vectorStore,
        EmbeddingPurposeOptions? embeddingPurpose,
        IRagDataManager? dataManager,
        EmbeddingVersioningOptions? options,
        IngestionOptions? ingestionOptions,
        ISparseEmbeddingGenerator? sparseGenerator,
        ILogger? logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(versionStore);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(vectorStore);

        var modelId = EmbeddingModelIdentity.Resolve(embedder, options, embeddingPurpose)
            ?? throw new InvalidOperationException(
                "Cannot re-index: the embedding model identity is unresolvable. The embedding generator " +
                "exposes no EmbeddingGeneratorMetadata with a model id — set EmbeddingVersioningOptions.ModelId " +
                "explicitly (UseEmbeddingVersioning(o => o.ModelId = \"...\")).");

        var run = new ReindexRun(
            versionStore, embedder, embeddingPurpose, vectorStore, dataManager, sparseGenerator, modelId,
            options?.IncludeUnstamped == true, ingestionOptions ?? new IngestionOptions(),
            logger ?? NullLogger.Instance);
        return await run.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The state of one <c>ReindexStaleAsync</c> run: what it reads, and what it collects.</summary>
    private sealed class ReindexRun(
        IEmbeddingVersionStore versionStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        IVectorStore vectorStore,
        IRagDataManager? dataManager,
        ISparseEmbeddingGenerator? sparseGenerator,
        string modelId,
        bool includeUnstamped,
        IngestionOptions batchOptions,
        ILogger log)
    {
        private readonly List<string> _reindexed = [];
        private readonly List<string> _reportedStale = [];
        private readonly List<(string DocumentId, string Error)> _failed = [];
        private readonly List<string> _unstamped = [];

        public async Task<ReindexResult> ExecuteAsync(CancellationToken ct)
        {
            var entries = await versionStore.GetAllAsync(ct).ConfigureAwait(false);
            await ReindexStampedAsync(entries, ct).ConfigureAwait(false);

            // A document ingested before versioning was on has no stamp, so the pass above never
            // saw it. Only the data manager knows which documents exist; without one there is
            // nothing to list (#1114).
            if (dataManager is not null)
                await ReindexUnstampedAsync(dataManager, entries, ct).ConfigureAwait(false);

            return new ReindexResult
            {
                Reindexed = _reindexed,
                ReportedStale = _reportedStale,
                Failed = _failed,
                Unstamped = _unstamped,
            };
        }

        private async Task ReindexStampedAsync(IReadOnlyList<EmbeddingVersionStamp> entries, CancellationToken ct)
        {
            int? currentDimension = null;

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();

                if (string.Equals(entry.ModelId, modelId, StringComparison.Ordinal))
                {
                    currentDimension ??= await ProbeDimensionAsync(embedder, embeddingPurpose, ct).ConfigureAwait(false);
                    if (entry.Dimension == currentDimension.Value)
                        continue; // fresh
                }

                if (dataManager is null)
                {
                    _reportedStale.Add(entry.DocumentId);
                    continue;
                }

                await TryReindexAsync(dataManager, entry.DocumentId, requireStamp: true, ct).ConfigureAwait(false);
            }
        }

        private async Task ReindexUnstampedAsync(
            IRagDataManager manager, IReadOnlyList<EmbeddingVersionStamp> entries, CancellationToken ct)
        {
            var stamped = new HashSet<string>(entries.Select(e => e.DocumentId), StringComparer.Ordinal);
            var documents = await manager.GetDocumentsAsync(ct).ConfigureAwait(false);
            foreach (var document in documents ?? [])
            {
                ct.ThrowIfCancellationRequested();

                var documentId = document.DocumentId.Value;
                if (stamped.Contains(documentId))
                    continue;

                if (includeUnstamped)
                    await TryReindexAsync(manager, documentId, requireStamp: false, ct).ConfigureAwait(false);
                else
                    _unstamped.Add(documentId);
            }
        }

        private async Task TryReindexAsync(
            IRagDataManager manager, string documentId, bool requireStamp, CancellationToken ct)
        {
            try
            {
                if (await ReindexAndStampAsync(manager, documentId, requireStamp, ct).ConfigureAwait(false))
                    _reindexed.Add(documentId);
                else
                    RagPipelineLog.ReindexDocumentDeleted(log, documentId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RagPipelineLog.ReindexDocumentFailed(log, documentId, ex);
                _failed.Add((documentId, ex.Message));
            }
        }

        /// <summary>
        /// Re-embeds one document and stamps it, holding the document's lock from the chunk read to
        /// the stamp, so an ingest or a delete of it waits, and a delete that ran first is not undone
        /// by vectors embedded from chunks read before it (#1132). A delete that finished before the
        /// lock was taken but after the run read the stamps removed the stamp; when
        /// <paramref name="requireStamp"/> is set, such a document is skipped and this returns
        /// <see langword="false"/> (#1138).
        /// </summary>
        private async Task<bool> ReindexAndStampAsync(
            IRagDataManager manager, string documentId, bool requireStamp, CancellationToken ct)
        {
            using var held = await DocumentLocks.Shared.AcquireAsync(documentId, ct).ConfigureAwait(false);
            var chunks = await ReadChunksAsync(manager, documentId, ct).ConfigureAwait(false);

            // Read after the chunks: a delete that also removed the chunks has already failed the
            // document above, so only a document that still has chunks costs this read.
            if (requireStamp && !await IsStampedAsync(documentId, ct).ConfigureAwait(false))
                return false;

            var dimension = await ReindexChunksAsync(
                embedder, embeddingPurpose, vectorStore, sparseGenerator, chunks, documentId, batchOptions, log, ct).ConfigureAwait(false);
            await versionStore.SetAsync(documentId, modelId, dimension, ct).ConfigureAwait(false);
            return true;
        }

        private async Task<bool> IsStampedAsync(string documentId, CancellationToken ct)
        {
            var stamps = await versionStore.GetAllAsync(ct).ConfigureAwait(false);
            return stamps.Any(s => string.Equals(s.DocumentId, documentId, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// DI convenience overload: resolves the version store (required —
    /// <c>UseEmbeddingVersioning</c> must have been called), embedder, vector store, and
    /// the optional data manager, options, and sparse generator from
    /// <paramref name="services"/>. Pass <paramref name="ingestionOptions"/> to tune
    /// <see cref="IngestionOptions.EmbedBatchSize"/> for the re-embedding calls.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// No <see cref="IEmbeddingVersionStore"/> is registered.
    /// </exception>
    public static Task<ReindexResult> ReindexStaleAsync(
        this IRagPipeline pipeline,
        IServiceProvider services,
        IngestionOptions? ingestionOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(services);

        var versionStore = services.GetService<IEmbeddingVersionStore>()
            ?? throw new InvalidOperationException(
                "ReindexStaleAsync requires an IEmbeddingVersionStore — call UseEmbeddingVersioning when configuring Rag.NET.");

        return pipeline.ReindexStaleAsync(
            versionStore,
            services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>(),
            services.GetRequiredService<IVectorStore>(),
            services.GetService<EmbeddingPurposeOptions>(),
            services.GetService<IRagDataManager>(),
            services.GetService<EmbeddingVersioningOptions>(),
            ingestionOptions,
            services.GetService<ISparseEmbeddingGenerator>(),
            services.GetService<ILoggerFactory>()?.CreateLogger(typeof(RagPipelineReindexExtensions)),
            cancellationToken);
    }

    /// <summary>Learns the current model's output dimension by embedding one probe text.</summary>
    private static async Task<int> ProbeDimensionAsync(
        IEmbeddingGenerator<string, Embedding<float>> embedder, EmbeddingPurposeOptions? embeddingPurpose, CancellationToken ct)
    {
        // The probe embeds the way the chunks do, so a hook that changes the dimension per purpose
        // is measured for the purpose the stored vectors were made for (#888).
        var generated = await embedder.EmbedAsync([DimensionProbeText], EmbeddingPurpose.Document, embeddingPurpose, ct)
            .ConfigureAwait(false);
        if (generated.Count == 0)
        {
            throw new InvalidOperationException(
                "Embedding generator returned no embedding for the dimension probe; cannot determine the current vector dimension.");
        }

        return generated[0].Vector.Length;
    }

    /// <summary>Reads one document's stored chunks; a document with none cannot be re-embedded.</summary>
    private static async Task<IReadOnlyList<TextChunk>> ReadChunksAsync(
        IRagDataManager dataManager, string documentId, CancellationToken ct)
    {
        var chunks = await dataManager.GetChunksAsync(documentId, ct).ConfigureAwait(false);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException(
                $"The data manager returned no stored chunks for document '{documentId}'; re-ingest it from its source.");
        }

        return chunks;
    }

    /// <summary>
    /// Re-embeds one document's stored chunks (batched by
    /// <see cref="IngestionOptions.EmbedBatchSize"/>), re-stores dense (and, when
    /// available, sparse) vectors, and returns the new dense dimension.
    /// </summary>
    private static async Task<int> ReindexChunksAsync(
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        IVectorStore vectorStore,
        ISparseEmbeddingGenerator? sparseGenerator,
        IReadOnlyList<TextChunk> chunks,
        string documentId,
        IngestionOptions options,
        ILogger logger,
        CancellationToken ct)
    {
        var vectors = await EmbedInBatchesAsync(embedder, embeddingPurpose, chunks, options, documentId, ct).ConfigureAwait(false);

        var embedded = new List<EmbeddedChunk>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
            embedded.Add(new EmbeddedChunk { Chunk = chunks[i], Embedding = vectors[i] });

        // Delete-first: StoreAsync replaces by (DocumentId, ChunkIndex), so stale vectors
        // under chunk indices beyond the current chunk count would otherwise survive in the
        // wrong embedding space. Deleting after re-embedding succeeded keeps the failure
        // window minimal; the brief search-visibility gap is acceptable because the document
        // was already returning wrong-embedding-space results. Sparse vectors are covered
        // too: DeleteByDocumentIdAsync removes them on the sparse-capable stores
        // (InMemoryVectorStore clears its postings; QdrantSparseVectorStore shares point ids
        // with the dense side; PineconeSparseVectorStore stores sparse values on the same
        // records, which the delete removes whole).
        await vectorStore.DeleteByDocumentIdAsync(documentId, ct).ConfigureAwait(false);
        await vectorStore.StoreAsync(embedded, ct).ConfigureAwait(false);
        await RegenerateSparseAsync(vectorStore, sparseGenerator, embedded, documentId, logger, ct).ConfigureAwait(false);

        return vectors[0].Length;
    }

    /// <summary>Sequential local batching loop; all chunks are re-embedded from stored text.</summary>
    private static async Task<ReadOnlyMemory<float>[]> EmbedInBatchesAsync(
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        EmbeddingPurposeOptions? embeddingPurpose,
        IReadOnlyList<TextChunk> chunks,
        IngestionOptions options,
        string documentId,
        CancellationToken ct)
    {
        var vectors = new ReadOnlyMemory<float>[chunks.Count];
        for (var start = 0; start < chunks.Count; start += options.EmbedBatchSize)
        {
            var count = Math.Min(options.EmbedBatchSize, chunks.Count - start);
            var texts = new List<string>(count);
            for (var i = 0; i < count; i++)
                texts.Add(chunks[start + i].Text);

            var generated = await embedder.EmbedAsync(texts, EmbeddingPurpose.Document, embeddingPurpose, ct)
                .ConfigureAwait(false);
            if (generated.Count != texts.Count)
            {
                throw new InvalidOperationException(
                    $"Embedding generator returned {generated.Count} embeddings for {texts.Count} inputs (document '{documentId}').");
            }

            for (var i = 0; i < generated.Count; i++)
                vectors[start + i] = generated[i].Vector;
        }

        return vectors;
    }

    /// <summary>
    /// Regenerates sparse vectors from the same stored text when a sparse generator and a
    /// sparse-capable store are both available. Degraded, never broken: a sparse failure
    /// is logged and the dense re-index still succeeds.
    /// </summary>
    private static async Task RegenerateSparseAsync(
        IVectorStore vectorStore,
        ISparseEmbeddingGenerator? sparseGenerator,
        IReadOnlyList<EmbeddedChunk> embedded,
        string documentId,
        ILogger logger,
        CancellationToken ct)
    {
        if (sparseGenerator is null || vectorStore is not ISparseSearchable sparseStore)
            return;

        try
        {
            var items = new List<(EmbeddedChunk Chunk, SparseVector Sparse)>(embedded.Count);
            foreach (var ec in embedded)
                items.Add((ec, await sparseGenerator.GenerateAsync(ec.Chunk.Text, ct).ConfigureAwait(false)));

            await sparseStore.StoreSparseAsync(items, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // A deliberate refusal is not a sparse failure: the document fails and keeps its old
        // version stamp, so a later run retries it (#938).
        catch (CallRefusedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RagPipelineLog.SparseStorageFailed(logger, documentId, ex);
        }
    }
}
