using System.Runtime.ExceptionServices;
using Rag.NET.Models;

namespace Rag.NET.Abstractions;

/// <summary>
/// Generates a hypothetical document that would ideally answer a given query.
/// The hypothetical document text is embedded and used for vector similarity search
/// in place of the query, improving recall for asymmetric retrieval (short query vs. long document).
/// </summary>
public interface IHypotheticalDocumentGenerator
{
    /// <summary>
    /// Generates a hypothetical document for <paramref name="query"/>.
    /// The returned text is embedded and used as the search vector.
    /// On failure, callers fall back to embedding the original query directly.
    /// </summary>
    Task<string> GenerateAsync(string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates up to <paramref name="count"/> hypothetical documents for <paramref name="query"/>.
    /// Partial failures are tolerated: as long as at least one generation succeeds, the surviving
    /// documents are returned (so the result may contain fewer than <paramref name="count"/> entries).
    /// When every generation fails with an exception, the last exception is rethrown.
    /// A deliberate refusal (<see cref="CallRefusedException"/>, such as a spent cost
    /// budget) is not a partial failure: it propagates at once, even when other generations succeeded (#948).
    /// A refusal that allows degradation, a spent per-operation call budget, is one: that generation
    /// is dropped and the successful ones are returned (#1106).
    /// Empty responses are dropped; a non-throwing model that returns only empty text yields an empty list.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="GenerateAsync"/> sequentially <paramref name="count"/>
    /// times, so existing single-doc implementers keep working unchanged. Implementations are
    /// encouraged to override it with a parallel version.
    /// </remarks>
    Task<IReadOnlyList<string>> GenerateManyAsync(string query, int count, CancellationToken cancellationToken = default)
        => GenerateManySequentialAsync(this, query, count, cancellationToken);

    private static async Task<IReadOnlyList<string>> GenerateManySequentialAsync(
        IHypotheticalDocumentGenerator generator, string query, int count, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var docs = new List<string>(count);
        Exception? lastFailure = null;
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var doc = await generator.GenerateAsync(query, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(doc))
                    docs.Add(doc);
            }
            catch (OperationCanceledException) { throw; }
            // A deliberate refusal is not a model failure: it fails the query instead of degrading it (#948),
            // unless it allows degradation, as a spent per-operation call budget does (#1106).
            catch (CallRefusedException refusal) when (!refusal.AllowsDegradation) { throw; }
            catch (Exception ex)
            {
                lastFailure = ex;
            }
        }

        if (docs.Count == 0 && lastFailure is not null)
            ExceptionDispatchInfo.Capture(lastFailure).Throw();

        return docs;
    }
}
