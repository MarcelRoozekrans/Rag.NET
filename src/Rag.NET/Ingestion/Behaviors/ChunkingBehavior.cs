using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Telemetry;
using ZeroAlloc.Inject;

namespace Rag.NET.Ingestion.Behaviors;

[Singleton(As = typeof(ChunkingBehavior))]
public sealed class ChunkingBehavior : IIngestionBehavior
{
    /// <summary>
    /// The purpose hook. With one, a document with precomputed vectors is refused here, before any
    /// later behaviour writes tags or parent chunks for it (#888).
    /// </summary>
    [Inject(Required = false)] public EmbeddingPurposeOptions? EmbeddingPurposeOptions { get; set; }

    public async ValueTask<IngestionResult> HandleAsync(
        IngestionContext ctx, CancellationToken ct,
        Func<IngestionContext, CancellationToken, ValueTask<IngestionResult>> next)
    {
        using var activity = RagTelemetry.ActivitySource.StartActivity("ragnet.chunk");
        activity?.SetRagNetTag("ragnet.document.id", ctx.Metadata.DocumentId.Value);
        activity?.SetRagNetTag("ragnet.chunk.count", ctx.Chunks.Count);

        if (ctx.Chunks.Count == 0)
            return new IngestionResult
            {
                DocumentId = ctx.Metadata.DocumentId,
                ChunksStored = 0,
            };

        EmbeddingBehavior.RejectPrecomputedUnderAHook(ctx, EmbeddingPurposeOptions);

        ctx.Progress?.Report(new()
        {
            Stage = IngestionProgressStage.Chunking,
            DocumentId = ctx.Metadata.DocumentId,
            Current = ctx.Chunks.Count,
            Total = ctx.Chunks.Count,
            Message = $"Chunked into {ctx.Chunks.Count} chunks",
        });

        return await next(ctx, ct).ConfigureAwait(false);
    }
}
