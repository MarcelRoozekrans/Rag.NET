using System.Globalization;
using Rag.NET.Models;

namespace Rag.NET.Ingestion;

internal static class ParentChunkKeyHelper
{
    /// <summary>Alias of the canonical constant — see <see cref="ReservedMetadataKeys.ParentKey"/>.</summary>
    internal const string ParentKeyMetadata = ReservedMetadataKeys.ParentKey;

    internal static string GetParentKey(string documentId, int parentChunkIndex)
        => $"{documentId}:{parentChunkIndex}";

    /// <summary>
    /// Reads back a key made by <see cref="GetParentKey"/>. The index follows the last colon, because a
    /// document id may hold colons itself, as a URL does.
    /// </summary>
    internal static bool TryParseParentKey(string parentKey, out string documentId, out int parentChunkIndex)
    {
        var separator = parentKey.LastIndexOf(':');
        documentId = separator < 0 ? parentKey : parentKey[..separator];
        parentChunkIndex = 0;
        return separator >= 0
            && int.TryParse(
                parentKey.AsSpan(separator + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out parentChunkIndex);
    }

    internal static int FindParentIndex(IReadOnlyList<(int start, int end)> parentBoundaries, int childStart)
    {
        for (int i = 0; i < parentBoundaries.Count; i++)
        {
            if (childStart >= parentBoundaries[i].start && childStart <= parentBoundaries[i].end)
                return i;
        }

        // Fallback: assign to last parent
        return parentBoundaries.Count - 1;
    }
}
