using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.GraphRag.Tests;

/// <summary>A retrieval guard that replaces one word with <c>[REDACTED]</c>, as the regex guard does.</summary>
/// <param name="word">The word to redact.</param>
internal sealed class RedactingGuard(string word) : IRetrievalGuard
{
    public IReadOnlyList<SearchResult> Inspect(IReadOnlyList<SearchResult> results)
    {
        var redacted = new List<SearchResult>(results.Count);
        foreach (var result in results)
        {
            redacted.Add(result.Chunk.Text.Contains(word, StringComparison.Ordinal)
                ? result with { Chunk = result.Chunk with { Text = result.Chunk.Text.Replace(word, "[REDACTED]", StringComparison.Ordinal) } }
                : result);
        }

        return redacted;
    }
}
