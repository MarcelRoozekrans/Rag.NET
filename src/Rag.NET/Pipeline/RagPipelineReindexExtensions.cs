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
    /// This overload covers <paramref name="vectorStore"/> only: it calls no
    /// <see cref="IReindexParticipant"/>, so a store a package keeps beside it, such as GraphRAG's
    /// chunk store, is not re-embedded. Use the overload that takes the participants, or the
    /// <see cref="IServiceProvider"/> overload, which resolves them (#1189).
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
    /// through <paramref name="embeddingPurpose"/> (#888). Like that overload it covers
    /// <paramref name="vectorStore"/> only and calls no <see cref="IReindexParticipant"/> (#1189).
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
    public static Task<ReindexResult> ReindexStaleAsync(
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
        CancellationToken cancellationToken = default) =>
        pipeline.ReindexStaleAsync(
            versionStore, embedder, vectorStore, embeddingPurpose, participants: [], dataManager, options,
            ingestionOptions, sparseGenerator, logger, cancellationToken);

    /// <summary>
    /// Re-indexes every stale document as the overload without <paramref name="participants"/> does,
    /// and re-embeds what each participant holds with it (#1189): per document between core's read
    /// and stamp, and once per run for data that belongs to no single document. The
    /// <see cref="IServiceProvider"/> overload resolves the registered participants and calls this.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Per stale document, holding its lock: read the chunks, check the stamp, prepare every
    /// participant, embed the chunks, replace the document in <paramref name="vectorStore"/> with them
    /// and the participants' <see cref="IReindexWrite.DocumentChunks"/>, regenerate sparse vectors,
    /// write every prepared participant, stamp. Just before the replacement the document gets a stamp
    /// that is stale for every model, with <see cref="EmbeddingVersionStamp.Dimension"/> 0. The
    /// document is written in place and trimmed after where <see cref="IReindexWrite.DocumentChunks"/>
    /// says that is possible; otherwise it is deleted first. A failure in any step fails the document: it keeps its old stamp, or the unfinished one when the replacement
    /// had started, so the next run retries it with every participant, also after a switch back to
    /// the old model (#1367).
    /// </para>
    /// <para>
    /// After the documents, each participant's <see cref="IReindexParticipant.ReindexCorpusAsync"/>
    /// runs once; its outcomes join the result under their ids. Without a data manager it only
    /// reports, as documents are only reported.
    /// </para>
    /// <para>
    /// Every parameter is required so that no existing call becomes ambiguous.
    /// </para>
    /// </remarks>
    /// <param name="pipeline">The pipeline being re-indexed.</param>
    /// <param name="versionStore">The embedding version stamps.</param>
    /// <param name="embedder">The current dense embedding generator.</param>
    /// <param name="vectorStore">The store the re-embedded chunks go to.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="participants">The stores re-embedded with the documents.</param>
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
    public static Task<ReindexResult> ReindexStaleAsync(
        this IRagPipeline pipeline,
        IEmbeddingVersionStore versionStore,
        IEmbeddingGenerator<string, Embedding<float>> embedder,
        IVectorStore vectorStore,
        EmbeddingPurposeOptions? embeddingPurpose,
        IEnumerable<IReindexParticipant> participants,
        IRagDataManager? dataManager,
        EmbeddingVersioningOptions? options,
        IngestionOptions? ingestionOptions,
        ISparseEmbeddingGenerator? sparseGenerator,
        ILogger? logger,
        CancellationToken cancellationToken) =>
        pipeline.ReindexStaleAsync(
            versionStore, embedder, vectorStore, embeddingPurpose, participants, dataManager, options,
            ingestionOptions, sparseGenerator, logger, progress: null, cancellationToken);

    /// <summary>
    /// Re-indexes every stale document as the overload without <paramref name="progress"/> does, and
    /// reports how far it is (#1104).
    /// </summary>
    /// <remarks>
    /// Reported on the run's own path before each document and once after the last, so an exception
    /// from <paramref name="progress"/> ends the run. A cancelled run throws; the documents it
    /// finished keep their new stamp, so the next run starts at the first unfinished one. Every
    /// parameter is required so that no existing call becomes ambiguous.
    /// </remarks>
    /// <param name="pipeline">The pipeline being re-indexed.</param>
    /// <param name="versionStore">The embedding version stamps.</param>
    /// <param name="embedder">The current dense embedding generator.</param>
    /// <param name="vectorStore">The store the re-embedded chunks go to.</param>
    /// <param name="embeddingPurpose">The purpose hook; <see langword="null"/> passes no options.</param>
    /// <param name="participants">The stores re-embedded with the documents.</param>
    /// <param name="dataManager">Reads the stored chunk text; without it stale documents are only reported.</param>
    /// <param name="options">The versioning options, if any.</param>
    /// <param name="ingestionOptions">Sets the re-embedding batch size, if any.</param>
    /// <param name="sparseGenerator">Regenerates sparse vectors, if any.</param>
    /// <param name="logger">The logger, if any.</param>
    /// <param name="progress">Receives the progress, if any.</param>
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
        IEnumerable<IReindexParticipant> participants,
        IRagDataManager? dataManager,
        EmbeddingVersioningOptions? options,
        IngestionOptions? ingestionOptions,
        ISparseEmbeddingGenerator? sparseGenerator,
        ILogger? logger,
        IProgress<ReindexProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(participants);
        ArgumentNullException.ThrowIfNull(versionStore);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentNullException.ThrowIfNull(vectorStore);

        var modelId = EmbeddingModelIdentity.Resolve(embedder, options, embeddingPurpose)
            ?? throw new InvalidOperationException(
                "Cannot re-index: the embedding model identity is unresolvable. The embedding generator " +
                "exposes no EmbeddingGeneratorMetadata with a model id — set EmbeddingVersioningOptions.ModelId " +
                "explicitly (UseEmbeddingVersioning(o => o.ModelId = \"...\")).");

        var embedding = new ReindexEmbedding(
            embedder, modelId, embeddingPurpose, (ingestionOptions ?? new IngestionOptions()).EmbedBatchSize);
        var run = new ReindexRun(
            versionStore, embedding, vectorStore, [.. participants], dataManager, sparseGenerator,
            options?.IncludeUnstamped == true, progress, logger ?? NullLogger.Instance);
        return await run.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Why a run looks at a document.</summary>
    private enum DocumentWork
    {
        /// <summary>Its stamp names another model or width, or a re-index that did not finish.</summary>
        Stale,

        /// <summary>Its stamp is current, but a chunk of it may name no model.</summary>
        CheckChunks,

        /// <summary>It has no stamp.</summary>
        Unstamped,
    }

    /// <summary>The state of one <c>ReindexStaleAsync</c> run: what it reads, and what it collects.</summary>
    private sealed class ReindexRun(
        IEmbeddingVersionStore versionStore,
        ReindexEmbedding embedding,
        IVectorStore vectorStore,
        IReadOnlyList<IReindexParticipant> participants,
        IRagDataManager? dataManager,
        ISparseEmbeddingGenerator? sparseGenerator,
        bool includeUnstamped,
        IProgress<ReindexProgress>? progress,
        ILogger log)
    {
        private readonly List<string> _reindexed = [];
        private readonly List<string> _reportedStale = [];
        private readonly List<(string DocumentId, string Error)> _failed = [];
        private readonly List<string> _unstamped = [];
        private bool _lookupWarningLogged;

        public async Task<ReindexResult> ExecuteAsync(CancellationToken ct)
        {
            var entries = await versionStore.GetAllAsync(ct).ConfigureAwait(false);
            var work = await SelectStampedAsync(entries, ct).ConfigureAwait(false);

            // Listed before the first document when the run re-indexes them, so that the total counts
            // them.
            if (dataManager is not null && includeUnstamped)
            {
                foreach (var documentId in await ListUnstampedAsync(dataManager, entries, ct).ConfigureAwait(false))
                    work.Add((documentId, DocumentWork.Unstamped));
            }

            await ReindexDocumentsAsync(work, ct).ConfigureAwait(false);

            // A document ingested before versioning was on has no stamp, so the pass above never
            // saw it. Only the data manager knows which documents exist; without one there is
            // nothing to list (#1114).
            if (dataManager is not null && !includeUnstamped)
                _unstamped.AddRange(await ListUnstampedAsync(dataManager, entries, ct).ConfigureAwait(false));

            await ReindexCorpusAsync(ct).ConfigureAwait(false);

            return new ReindexResult
            {
                Reindexed = _reindexed,
                ReportedStale = _reportedStale,
                Failed = _failed,
                Unstamped = _unstamped,
            };
        }

        /// <summary>
        /// The documents with a stamp that the run has to look at: the stale ones and, with
        /// <c>IncludeUnstamped</c>, the current ones. Without a data manager it lists the stale ones
        /// as reported and selects none.
        /// </summary>
        private async Task<List<(string DocumentId, DocumentWork Work)>> SelectStampedAsync(
            IReadOnlyList<EmbeddingVersionStamp> entries, CancellationToken ct)
        {
            var work = new List<(string DocumentId, DocumentWork Work)>();
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();

                var current = !entry.IsUnfinished
                    && string.Equals(entry.ModelId, embedding.ModelId, StringComparison.Ordinal)
                    && entry.Dimension == await embedding.GetDimensionAsync(ct).ConfigureAwait(false);
                if (dataManager is null)
                {
                    if (!current)
                        _reportedStale.Add(entry.DocumentId);
                }
                else if (!current)
                {
                    work.Add((entry.DocumentId, DocumentWork.Stale));
                }
                else if (includeUnstamped)
                {
                    work.Add((entry.DocumentId, DocumentWork.CheckChunks));
                }
            }

            return work;
        }

        private async Task ReindexDocumentsAsync(List<(string DocumentId, DocumentWork Work)> work, CancellationToken ct)
        {
            for (var done = 0; done < work.Count; done++)
            {
                var (documentId, kind) = work[done];
                progress?.Report(new ReindexProgress { Done = done, Total = work.Count, DocumentId = documentId });
                ct.ThrowIfCancellationRequested();

                if (kind == DocumentWork.CheckChunks)
                    await ReindexIfChunksLackStampAsync(dataManager!, documentId, ct).ConfigureAwait(false);
                else
                    await TryReindexAsync(dataManager!, documentId, requireStamp: kind == DocumentWork.Stale, ct).ConfigureAwait(false);
            }

            progress?.Report(new ReindexProgress { Done = work.Count, Total = work.Count });
        }

        /// <summary>
        /// Re-indexes a document whose own stamp is current when a stored chunk of it names no model
        /// (#1104), which is the way out for a store that cannot set metadata.
        /// </summary>
        private async Task ReindexIfChunksLackStampAsync(IRagDataManager manager, string documentId, CancellationToken ct)
        {
            if (IWriteTargetLookup.Of(vectorStore) is not { } lookup)
            {
                if (!_lookupWarningLogged)
                    RagPipelineLog.ChunkStampsUnreadable(log, vectorStore.GetType().Name);
                _lookupWarningLogged = true;
                return;
            }

            try
            {
                // Looked at under the lock, so a version ingested meanwhile is not taken for this one.
                using var held = await DocumentLocks.Shared.AcquireAsync(documentId, ct).ConfigureAwait(false);
                var chunks = await manager.GetChunksAsync(documentId, ct).ConfigureAwait(false);
                if (chunks.Count == 0 || !await HoldsUnstampedChunkAsync(lookup, documentId, chunks, ct).ConfigureAwait(false))
                    return;

                if (!await IsStampedAsync(documentId, ct).ConfigureAwait(false))
                {
                    RagPipelineLog.ReindexDocumentDeleted(log, documentId);
                    return;
                }

                await ReplaceAndStampAsync(documentId, chunks, ct).ConfigureAwait(false);
                _reindexed.Add(documentId);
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
        /// Whether the document's first chunk, its first RAPTOR summary or its first graph chunk in a
        /// shared store is stored without a stamp. One lookup: each kind is written as a whole, the
        /// summaries from one past the last chunk up and the graph chunks from -1 down.
        /// </summary>
        private static async Task<bool> HoldsUnstampedChunkAsync(
            IChunkLookup lookup, string documentId, IReadOnlyList<TextChunk> chunks, CancellationToken ct)
        {
            var stored = await lookup.GetChunksAsync(
                [
                    new ChunkKey(documentId, chunks.Min(c => c.ChunkIndex)),
                    new ChunkKey(documentId, chunks.Max(c => c.ChunkIndex) + 1),
                    new ChunkKey(documentId, -1),
                ],
                ct).ConfigureAwait(false);
            return stored.Any(c => !EmbeddingModelStamp.IsStamped(c));
        }

        /// <summary>The documents the data manager holds that have no stamp.</summary>
        private static async Task<IReadOnlyList<string>> ListUnstampedAsync(
            IRagDataManager manager, IReadOnlyList<EmbeddingVersionStamp> entries, CancellationToken ct)
        {
            var stamped = new HashSet<string>(entries.Select(e => e.DocumentId), StringComparer.Ordinal);
            var documents = await manager.GetDocumentsAsync(ct).ConfigureAwait(false);
            IReadOnlyList<string> unstamped =
                [.. (documents ?? []).Select(d => d.DocumentId.Value).Where(id => !stamped.Contains(id))];

            // A manager need not look at the token itself, and a run without participants ends here.
            ct.ThrowIfCancellationRequested();
            return unstamped;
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

            await ReplaceAndStampAsync(documentId, chunks, ct).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Re-embeds and replaces one document and what the participants hold of it, then stamps it. The
        /// caller holds the document's lock.
        /// </summary>
        /// <remarks>
        /// Just before the first write the document gets an unfinished stamp. A failure or a
        /// cancellation after that can leave vectors of two models, and neither the old stamp nor a
        /// missing one would send every later run back: the old one looks fresh after a switch back
        /// to its model, or when it already named this one, and a missing one needs
        /// <c>IncludeUnstamped</c> (#1367). A failure before the first write leaves the stamp alone,
        /// because it is still right.
        /// </remarks>
        private async Task ReplaceAndStampAsync(
            string documentId, IReadOnlyList<TextChunk> chunks, CancellationToken ct)
        {
            // Before the replacement: a participant whose store is the document store reads what the
            // replacement below removes, and hands it over in DocumentChunks or writes it back
            // after the store (#1189).
            var writes = new List<IReindexWrite>(participants.Count);
            foreach (var participant in participants)
            {
                ThrowIfOtherStore(participant, vectorStore);
                if (await participant.PrepareDocumentAsync(documentId, embedding, ct).ConfigureAwait(false) is not { } write)
                    continue;

                ThrowIfForeign(participant, write, documentId);
                writes.Add(write);
            }

            var dimension = await ReindexChunksAsync(
                embedding, vectorStore, sparseGenerator, OwnChunks(chunks, writes), writes,
                documentId, log,
                token => versionStore.SetAsync(documentId, embedding.ModelId, EmbeddingVersionStamp.UnfinishedDimension, token),
                ct).ConfigureAwait(false);

            foreach (var write in writes)
                await write.WriteAsync(ct).ConfigureAwait(false);

            await versionStore.SetAsync(documentId, embedding.ModelId, dimension, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Runs every participant's corpus pass once and files its outcomes with the documents'. A
        /// pass that throws is listed under the participant's type name, and the others still run.
        /// </summary>
        private async Task ReindexCorpusAsync(CancellationToken ct)
        {
            if (participants.Count == 0)
                return;

            var mode = new ReindexCorpusMode { ReportOnly = dataManager is null, IncludeUnstamped = includeUnstamped };
            foreach (var participant in participants)
            {
                ct.ThrowIfCancellationRequested();

                IReadOnlyList<ReindexOutcome> outcomes;
                try
                {
                    outcomes = await participant.ReindexCorpusAsync(embedding, mode, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var name = participant.GetType().FullName ?? participant.GetType().Name;
                    RagPipelineLog.ReindexCorpusFailed(log, name, ex);
                    _failed.Add((name, ex.Message));
                    continue;
                }

                foreach (var outcome in outcomes)
                    Record(outcome);
            }
        }

        private void Record(ReindexOutcome outcome)
        {
            switch (outcome.Kind)
            {
                case ReindexOutcomeKind.Reindexed:
                    _reindexed.Add(outcome.DocumentId);
                    break;
                case ReindexOutcomeKind.ReportedStale:
                    _reportedStale.Add(outcome.DocumentId);
                    break;
                case ReindexOutcomeKind.Unstamped:
                    _unstamped.Add(outcome.DocumentId);
                    break;
                default:
                    _failed.Add((outcome.DocumentId, outcome.Error ?? "Re-indexing failed."));
                    break;
            }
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
    /// the optional purpose hook, data manager, options, sparse generator and every registered
    /// <see cref="IReindexParticipant"/> from <paramref name="services"/>, so the stores a package
    /// such as GraphRAG registers are re-embedded with the documents (#1189). Pass <paramref name="ingestionOptions"/> to tune
    /// <see cref="IngestionOptions.EmbedBatchSize"/> for the re-embedding calls.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// No <see cref="IEmbeddingVersionStore"/> is registered.
    /// </exception>
    public static Task<ReindexResult> ReindexStaleAsync(
        this IRagPipeline pipeline,
        IServiceProvider services,
        IngestionOptions? ingestionOptions = null,
        CancellationToken cancellationToken = default) =>
        pipeline.ReindexStaleAsync(services, ingestionOptions, progress: null, cancellationToken);

    /// <summary>
    /// Re-indexes every stale document as the <see cref="IServiceProvider"/> overload without
    /// <paramref name="progress"/> does, and reports how far it is (#1104).
    /// </summary>
    /// <remarks>
    /// Reported on the run's own path before each document and once after the last, so an exception
    /// from <paramref name="progress"/> ends the run. A cancelled run throws; the documents it
    /// finished keep their new stamp, so the next run starts at the first unfinished one. Every
    /// parameter is required so that no existing call becomes ambiguous.
    /// </remarks>
    /// <param name="pipeline">The pipeline being re-indexed.</param>
    /// <param name="services">The container with the stores, the embedder and the participants.</param>
    /// <param name="ingestionOptions">Sets the re-embedding batch size, if any.</param>
    /// <param name="progress">Receives the progress, if any.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <exception cref="InvalidOperationException">
    /// No <see cref="IEmbeddingVersionStore"/> is registered, or the embedding model identity is unresolvable.
    /// </exception>
    public static Task<ReindexResult> ReindexStaleAsync(
        this IRagPipeline pipeline,
        IServiceProvider services,
        IngestionOptions? ingestionOptions,
        IProgress<ReindexProgress>? progress,
        CancellationToken cancellationToken)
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
            services.GetServices<IReindexParticipant>(),
            services.GetService<IRagDataManager>(),
            services.GetService<EmbeddingVersioningOptions>(),
            ingestionOptions,
            services.GetService<ISparseEmbeddingGenerator>(),
            services.GetService<ILoggerFactory>()?.CreateLogger(typeof(RagPipelineReindexExtensions)),
            progress,
            cancellationToken);
    }

    /// <summary>
    /// The document's own chunks to store: none when a participant's chunks are stored in their place.
    /// </summary>
    private static IReadOnlyList<TextChunk> OwnChunks(IReadOnlyList<TextChunk> chunks, List<IReindexWrite> writes) =>
        writes.Exists(w => w.ReplacesDocumentsOwnChunks && w.DocumentChunks.Count > 0) ? [] : chunks;

    /// <summary>
    /// Refuses a participant whose document chunks live in another store than the run writes to,
    /// before it reads or embeds anything.
    /// </summary>
    private static void ThrowIfOtherStore(IReindexParticipant participant, IVectorStore vectorStore)
    {
        if (participant.DocumentStore is { } store && !ReferenceEquals(store, vectorStore))
        {
            throw new InvalidOperationException(
                $"{participant.GetType().Name} keeps chunks in another vector store than the one being re-indexed, so "
                + "the run would copy them between the two. Pass the store the participant was registered with, or "
                + "leave the participant out.");
        }
    }

    /// <summary>
    /// Refuses a participant's chunk that is filed under another document: the run would store it
    /// without that document's lock and without changing its stamp.
    /// </summary>
    private static void ThrowIfForeign(IReindexParticipant participant, IReindexWrite write, string documentId)
    {
        foreach (var chunk in write.DocumentChunks)
        {
            var owner = chunk.Chunk.DocumentId.Value;
            if (!string.Equals(owner, documentId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"{participant.GetType().Name} returned a chunk of document '{owner}' while document "
                    + $"'{documentId}' was re-indexed. {nameof(IReindexWrite.DocumentChunks)} may hold chunks of the "
                    + "document being re-indexed only.");
            }
        }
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
    /// Re-embeds one document's stored chunks through the run's <see cref="ReindexEmbedding"/>
    /// (batched by <see cref="IngestionOptions.EmbedBatchSize"/>), re-stores with the participants' chunks dense (and, when
    /// available, sparse) vectors, and returns the new dense dimension. <paramref name="beforeWrite"/>
    /// runs once everything is embedded, right before the first write.
    /// </summary>
    private static async Task<int> ReindexChunksAsync(
        ReindexEmbedding embedding,
        IVectorStore vectorStore,
        ISparseEmbeddingGenerator? sparseGenerator,
        IReadOnlyList<TextChunk> chunks,
        IReadOnlyList<IReindexWrite> writes,
        string documentId,
        ILogger logger,
        Func<CancellationToken, Task> beforeWrite,
        CancellationToken ct)
    {
        var vectors = await embedding.EmbedDocumentsAsync([.. chunks.Select(c => c.Text)], ct).ConfigureAwait(false);

        var embedded = new List<EmbeddedChunk>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
            embedded.Add(new EmbeddedChunk { Chunk = chunks[i], Embedding = vectors[i] });

        // The participants' chunks go in the same replacement, so they are never absent when the
        // store can write in place (#1104). Anything else under the id, such as chunks beyond the
        // current count, is in the wrong embedding space and goes. The replacement writes first and
        // trims after where it can, and deletes first otherwise; its remarks give the conditions.
        // Sparse vectors are covered too: it clears those a dense write leaves behind.
        // Those that get no sparse vector go last, so the others are the first ones in the list.
        embedded.AddRange(writes.Where(w => w is not IDenseOnlyReindexWrite).SelectMany(w => w.DocumentChunks));
        var withSparse = embedded.Count;
        embedded.AddRange(writes.Where(w => w is IDenseOnlyReindexWrite).SelectMany(w => w.DocumentChunks));

        // A participant's chunk was read back from the store with the stamp of its old model.
        var stamped = EmbeddingModelStamp.Apply(embedded, embedding.ModelId);

        // An embedder or a version store need not look at the token, and a run cancelled by now has
        // changed nothing, so the document keeps its stamp.
        ct.ThrowIfCancellationRequested();
        await beforeWrite(ct).ConfigureAwait(false);
        await DocumentReplacement.StoreReplacingAsync(vectorStore, stamped, [documentId], ct).ConfigureAwait(false);
        await RegenerateSparseAsync(vectorStore, sparseGenerator, [.. stamped.Take(withSparse)], documentId, logger, ct).ConfigureAwait(false);

        return embedded[0].Embedding.Length;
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
        // A deliberate refusal is not a sparse failure: the document fails and keeps its
        // unfinished stamp, so a later run retries it (#938).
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
