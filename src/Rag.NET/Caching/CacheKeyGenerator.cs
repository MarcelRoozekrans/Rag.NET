using System.Security.Cryptography;
using System.Text;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Caching;

internal static class CacheKeyGenerator
{
    internal static string ForEmbedding(string textToEmbed)
    {
        return "rag:embed:" + Hash(textToEmbed);
    }

    /// <summary>
    /// The embedding-cache key for <paramref name="textToEmbed"/> embedded for
    /// <paramref name="purpose"/>. Without a hook it is the key <see cref="ForEmbedding(string)"/>
    /// gives, so existing entries stay valid. With one, the purpose and the profile join the key:
    /// the same text yields different vectors per purpose, and per profile (#888). Its own prefix
    /// keeps it apart from every legacy key, whatever the text.
    /// </summary>
    internal static string ForEmbedding(
        string textToEmbed, EmbeddingPurpose purpose, EmbeddingPurposeOptions? embeddingPurpose)
    {
        if (embeddingPurpose is null)
            return ForEmbedding(textToEmbed);

        return "rag:embed:purpose:" + Hash(embeddingPurpose.Profile + "#" + purpose + "#" + textToEmbed);
    }

    internal static string ForResult(string query, RetrievalOptions options)
    {
        var sb = new StringBuilder();
        sb.Append(query);
        sb.Append('|').Append(options.TopK);
        sb.Append('|').Append(options.MinScore);
        sb.Append('|').Append(options.UseHybridSearch);
        sb.Append('|').Append(options.UseRedundancyFilter);
        sb.Append('|').Append(options.RedundancyThreshold);
        sb.Append('|').Append(options.UseMultiQuery);
        sb.Append('|').Append(options.UseReranking);
        sb.Append('|').Append(options.CandidateCount);
        sb.Append('|').Append(options.UseHyde);
        sb.Append('|').Append(options.UseLostInTheMiddleReordering);
        sb.Append('|').Append(options.UseParentDocument);

        // Only when set, so that entries cached before the option existed stay valid.
        if (options.MaxResultsPerDocument is { } maxPerDocument)
            sb.Append("|maxPerDocument=").Append(maxPerDocument);

        if (options.MetadataFilter is { Count: > 0 })
        {
            var sortedKeys = options.MetadataFilter.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            foreach (var key in sortedKeys)
            {
                // Kind is part of the key: a Number 3 and a String "3" filter must not share
                // a cache entry — they match different chunks.
                var value = options.MetadataFilter[key];
                sb.Append('|').Append(key).Append('=').Append((int)value.Kind).Append(':').Append(value.ToString());
            }
        }

        return "rag:result:" + Hash(sb.ToString());
    }

    private static string Hash(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
