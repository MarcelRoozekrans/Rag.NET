using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Telemetry;
using ZeroAlloc.Inject;
using ZeroAlloc.Results;
using ZeroAlloc.Validation;

namespace Rag.NET.Ingestion;

/// <summary>
/// Thin facade over the ingestion pipeline.
/// Replaces <see cref="DocumentIngestor"/>.
/// </summary>
[Singleton(As = typeof(IIngestor))]
public sealed class PipelineIngestor : IIngestor
{
    [Inject] public Pipeline<IngestionContext, IngestionResult> Pipeline { get; set; } = null!;
    [Inject] public IVectorStore VectorStore { get; set; } = null!;
    [Inject] public IBm25Index Bm25Index { get; set; } = null!;
    [Inject] public ChunkingOptions ChunkingOptions { get; set; } = null!;
    [Inject(Required = false)] public IParentChunkStore? ParentStore { get; set; }
    [Inject(Required = false)] public IRagDataManager? DataManager { get; set; }
    [Inject(Required = false)] public IEmbeddingVersionStore? VersionStore { get; set; }

    /// <summary>Stores outside this assembly that hold document-derived data — see #338.</summary>
    /// <remarks>
    /// A collection, and defaulted to empty, so a package registering one needs no coordination
    /// with core and none being registered is the ordinary case rather than a missing dependency.
    /// <c>IRaptorLeafStore</c> is the first: it lives in <c>Rag.NET.Raptor.Store</c>, which this
    /// assembly cannot reference, so before this it was simply never told about deletions.
    /// </remarks>
    [Inject] public IEnumerable<IDocumentScopedStore> DocumentScopedStores { get; set; } = [];

    /// <summary>
    /// Told about a delete after the document-scoped stores, and never on ingest (#1112).
    /// </summary>
    [Inject] public IEnumerable<IDocumentDeletionHook> DeletionHooks { get; set; } = [];
    [Inject(Required = false)] public ILogger<PipelineIngestor>? Logger { get; set; }

    /// <summary>Registered by <c>UseCallBudgets</c>; a per-call cap without it fails validation (#1106).</summary>
    [Inject(Required = false)] public CallBudgetOptions? CallBudgets { get; set; }

    /// <summary>
    /// Orders an ingest and a delete of one document, and two ingests of it (#1129), and against a
    /// re-index of it (#1132), which shares the table.
    /// </summary>
    private readonly DocumentLocks _documents = DocumentLocks.Shared;


    public async Task<Result<IngestionResult, RagError>> IngestAsync(
        Stream document,
        DocumentMetadata metadata,
        IngestionOptions? options = null,
        IProgress<IngestionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var invalid = ValidateRequest(document, metadata, options);
        if (invalid is not null)
            return invalid.Value;

        // Held for the whole run, so a delete of this document waits for it and then removes
        // everything it wrote, and a second ingest of it does not interleave with this one.
        using var held = await _documents.AcquireAsync(metadata.DocumentId.Value, cancellationToken).ConfigureAwait(false);
        return await RunAsync(document, metadata, options, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs the pipeline for a validated request whose document is held.</summary>
    private async Task<Result<IngestionResult, RagError>> RunAsync(
        Stream document,
        DocumentMetadata metadata,
        IngestionOptions? options,
        IProgress<IngestionProgress>? progress,
        CancellationToken cancellationToken)
    {
        var ctx = new IngestionContext
        {
            Stream = document,
            Metadata = metadata,
            Options = options,
            Progress = progress,
        };

        // Always a fresh scope: each document starts with its own budget, and an ingest run from
        // inside a query does not spend the query's (#1106).
        using var budget = LlmCallScope.BeginDocument(options?.MaxLlmCalls, options?.MaxLlmTokens);
        using var activity = RagTelemetry.ActivitySource.StartActivity("ragnet.ingest");
        activity?.SetRagNetTag("ragnet.document.id", metadata.DocumentId.Value);
        activity?.SetRagNetTag("ragnet.content.type", metadata.ContentType);

        using var scope = Logger?.BeginScope(new Dictionary<string, object>(StringComparer.Ordinal) { ["document_id"] = metadata.DocumentId.Value });

        var sw = Stopwatch.StartNew();
        try
        {
            var result = await Pipeline.ExecuteAsync(ctx, cancellationToken).ConfigureAwait(false);
            activity?.SetRagNetTag("ragnet.chunk.count", result.ChunksStored);
            return Result<IngestionResult, RagError>.Success(result);
        }
        catch (NoParserFoundException ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RagTelemetry.IngestErrors.Add(1);
            return Result<IngestionResult, RagError>.Failure(new RagError.NoParserFound(ex.ContentType));
        }
        catch (OperationCanceledException) { throw; }
        catch (ModelCallException ex)
        {
            // Before this case existed the catch-all below reported a failed completion as
            // StorageFailed, whose own remarks scope it to IVectorStore/persistence — so an
            // operator was sent to inspect a store that had not been asked to do anything (#504).
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RagTelemetry.IngestErrors.Add(1);
            return Result<IngestionResult, RagError>.Failure(new RagError.ModelCallFailed(ex));
        }
        catch (CallRefusedException ex)
        {
            // A refusal is not a storage failure either: no store, and no model, was called (#937).
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RagTelemetry.IngestErrors.Add(1);
            return Result<IngestionResult, RagError>.Failure(new RagError.CallRefused(ex));
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RagTelemetry.IngestErrors.Add(1);
            return Result<IngestionResult, RagError>.Failure(new RagError.StorageFailed(ex));
        }
        finally
        {
            CallBudgetTelemetry.Tag(activity);
            sw.Stop();
            RagTelemetry.IngestDuration.Record(sw.Elapsed.TotalMilliseconds);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Waits for an ingest of the same document that is still running, then removes what it wrote
    /// too (#1129). Per instance of this class only; see <c>docs/guide/ingestion.md</c>.
    /// </remarks>
    public async Task DeleteAsync(string documentId, CancellationToken cancellationToken = default)
    {
        using var held = await _documents.AcquireAsync(documentId, cancellationToken).ConfigureAwait(false);

        await VectorStore.DeleteByDocumentIdAsync(documentId, cancellationToken).ConfigureAwait(false);
        Bm25Index.Remove(documentId);
        ParentStore?.Remove(documentId);
        DataManager?.Remove(documentId);
        if (VersionStore is not null)
            await VersionStore.RemoveAsync(documentId, cancellationToken).ConfigureAwait(false);

        // Everything above is an interface in Rag.NET.Abstractions. So is this one, and for the
        // same reason -- but it is a collection because the stores implementing it live in
        // packages core cannot name. Without it a deleted document's RAPTOR leaves survived, and
        // the next corpus build turned them into a searchable summary carrying no document id.
        foreach (var store in DocumentScopedStores)
            await store.RemoveDocumentAsync(documentId, cancellationToken).ConfigureAwait(false);

        // Stores that handle re-ingest themselves and hear about deletes only. GraphRAG's graph is
        // one: it is written before StorageBehavior purges the scoped stores, so a scoped store
        // would delete it on every ingest.
        foreach (var hook in DeletionHooks)
            await hook.OnDocumentDeletedAsync(documentId, cancellationToken).ConfigureAwait(false);
    }

    private Result<IngestionResult, RagError>? ValidateRequest(
        Stream document, DocumentMetadata metadata, IngestionOptions? options)
    {
        var chunkingValidation = new ChunkingOptionsValidator().Validate(ChunkingOptions);
        if (!chunkingValidation.IsValid)
            return Result<IngestionResult, RagError>.Failure(
                new RagError.ValidationFailed(MapFailures(chunkingValidation.Failures)));

        var validationResult = new DocumentMetadataValidator().Validate(metadata);
        if (!validationResult.IsValid)
            return Result<IngestionResult, RagError>.Failure(
                new RagError.ValidationFailed(MapFailures(validationResult.Failures)));

        if (options is not null)
        {
            var optionsValidation = new IngestionOptionsValidator().Validate(options);
            if (!optionsValidation.IsValid)
                return Result<IngestionResult, RagError>.Failure(
                    new RagError.ValidationFailed(MapFailures(optionsValidation.Failures)));

            var budgetFailures = CallBudgetTelemetry.Validate(options.MaxLlmCalls, options.MaxLlmTokens, CallBudgets);
            if (budgetFailures.Count > 0)
                return Result<IngestionResult, RagError>.Failure(new RagError.ValidationFailed(budgetFailures));
        }

        if (!document.CanRead)
            return Result<IngestionResult, RagError>.Failure(new RagError.NonSeekableStream());

        return null;
    }

    private static IReadOnlyList<Models.ValidationFailure> MapFailures(ReadOnlySpan<ZeroAlloc.Validation.ValidationFailure> failures)
    {
        var result = new Models.ValidationFailure[failures.Length];
        for (var i = 0; i < failures.Length; i++)
            result[i] = new Models.ValidationFailure(failures[i].PropertyName, failures[i].ErrorMessage);
        return result;
    }
}
