using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.GraphRag.Tests;

/// <summary>A guard that redacts one word only in chunks carrying a given metadata value.</summary>
/// <param name="key">The metadata key that triggers redaction.</param>
/// <param name="value">The value that triggers redaction.</param>
/// <param name="word">The word to redact.</param>
internal sealed class MetadataRedactingGuard(string key, string value, string word) : IRetrievalGuard
{
    public IReadOnlyList<SearchResult> Inspect(IReadOnlyList<SearchResult> results)
    {
        var redacted = new List<SearchResult>(results.Count);
        foreach (var result in results)
        {
            var applies = result.Chunk.Metadata.TryGetValue(key, out var actual)
                && string.Equals(actual.ToString(), value, StringComparison.Ordinal);
            redacted.Add(applies
                ? result with { Chunk = result.Chunk with { Text = result.Chunk.Text.Replace(word, "[REDACTED]", StringComparison.Ordinal) } }
                : result);
        }

        return redacted;
    }
}
