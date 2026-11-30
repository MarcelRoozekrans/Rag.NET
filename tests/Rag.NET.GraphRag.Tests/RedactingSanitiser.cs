using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.GraphRag.Tests;

/// <summary>A sanitiser that replaces one word with <c>[REDACTED]</c> and records what it saw.</summary>
/// <param name="word">The word to redact.</param>
internal sealed class RedactingSanitiser(string word) : IChunkSanitiser
{
    private readonly Lock _gate = new();

    /// <summary>Every text the sanitiser was given, with the metadata it came with.</summary>
    public List<(string Text, IReadOnlyDictionary<string, MetadataValue> Metadata)> Seen { get; } = [];

    public string Sanitise(string text, IReadOnlyDictionary<string, MetadataValue> metadata)
    {
        lock (_gate)
        {
            Seen.Add((text, metadata));
        }

        return text.Contains(word, StringComparison.Ordinal)
            ? text.Replace(word, "[REDACTED]", StringComparison.Ordinal)
            : text;
    }
}
