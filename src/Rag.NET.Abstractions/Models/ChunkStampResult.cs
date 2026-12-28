namespace Rag.NET.Models;

/// <summary>Outcome of a <c>StampStoredChunksAsync</c> run.</summary>
public sealed record ChunkStampResult
{
    /// <summary>Chunks that had no stamp and got one.</summary>
    public required long Stamped { get; init; }

    /// <summary>
    /// Chunks that still have no stamp. Their document has no recorded model, or their metadata does
    /// not name their document, as with RAPTOR summaries and graph chunks. The call that returned
    /// this did not know which model embedded them.
    /// </summary>
    public required long Unstamped { get; init; }
}
