namespace Rag.NET.Abstractions;

/// <summary>The write half of <see cref="IReindexParticipant.PrepareDocumentAsync"/>.</summary>
public interface IReindexWrite
{
    /// <summary>Stores the re-embedded vectors. Runs after the document's own chunks are stored.</summary>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when written.</returns>
    Task WriteAsync(CancellationToken cancellationToken = default);
}
