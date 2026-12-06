using Microsoft.Extensions.AI;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Tests.Embeddings;

/// <summary>A purpose hook that returns one distinct, cached options instance per purpose.</summary>
internal static class PurposeHooks
{
    public static readonly EmbeddingGenerationOptions Query = new() { ModelId = "purpose:query" };
    public static readonly EmbeddingGenerationOptions Document = new() { ModelId = "purpose:document" };

    public static EmbeddingPurposeOptions Options(string profile = "test") =>
        new(profile, p => p == EmbeddingPurpose.Query ? Query : Document);
}
