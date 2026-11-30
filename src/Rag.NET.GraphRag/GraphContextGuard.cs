using Microsoft.Extensions.Logging;
using Rag.NET.Abstractions;
using Rag.NET.Models;

namespace Rag.NET.GraphRag;

/// <summary>
/// Runs the caller's retrieval guards over graph context before it reaches a prompt (#1111).
/// </summary>
/// <remarks>
/// <para>
/// Graph context never passes through the retrieval pipeline, so <c>RetrievalGuardBehavior</c>
/// never sees it, and graph items carry no <c>allowed_roles</c> or <c>trust_level</c> of their own.
/// What they do carry is provenance: the document chunks they were extracted from. So access is
/// decided by those chunks. They are read by key and run through the same
/// <see cref="IRetrievalGuard"/> chain, and an item may be shown only if every one of its source
/// chunks survives. Most restrictive wins, because a merged description or a community report holds
/// text from every source.
/// </para>
/// <para>
/// <b>It fails closed.</b> With a guard registered, an item whose sources cannot be read (the
/// store has no <see cref="IChunkLookup"/>, an id does not parse, a chunk is gone) cannot be shown,
/// because nothing proves the caller may see it. With no guard registered there is nothing to
/// enforce, and none of this runs.
/// </para>
/// </remarks>
internal sealed partial class GraphContextGuard
{
    private readonly IRetrievalGuard[] _guards;
    private readonly IVectorStore? _documentStore;
    private readonly ILogger _logger;

    /// <summary>Creates the guard.</summary>
    /// <param name="guards">The registered retrieval guards, in registration order.</param>
    /// <param name="documentStore">The store the source chunks are read from by key.</param>
    /// <param name="logger">Where unverifiable items are reported.</param>
    public GraphContextGuard(IEnumerable<IRetrievalGuard> guards, IVectorStore? documentStore, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(guards);

        _guards = [.. guards];
        _documentStore = documentStore;
        _logger = logger;
    }

    /// <summary>The guards this instance runs.</summary>
    public IReadOnlyList<IRetrievalGuard> Guards => _guards;

    /// <summary>Whether any guard is registered, and so whether graph context has to be checked.</summary>
    public bool IsActive => _guards.Length > 0;

    /// <summary>Reads the named source chunks and runs every guard over them.</summary>
    /// <param name="chunkIds">Provenance ids in <see cref="GraphChunkId"/> form; repeats are fine.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The chunks the caller may see, redacted as the guards left them.</returns>
    public async Task<CheckedSources> CheckSourcesAsync(IEnumerable<string> chunkIds, CancellationToken ct)
    {
        if (_documentStore is not IChunkLookup { SupportsChunkLookup: true } lookup)
        {
            LogNoChunkLookup(_logger, _documentStore?.GetType().Name ?? "none");
            return CheckedSources.None;
        }

        var keys = new HashSet<ChunkKey>();
        foreach (var id in chunkIds)
        {
            if (GraphChunkId.TryParse(id, out var key))
            {
                _ = keys.Add(key);
            }
        }

        if (keys.Count == 0)
        {
            return CheckedSources.None;
        }

        var chunks = await lookup.GetChunksAsync([.. keys], ct).ConfigureAwait(false);

        var read = new HashSet<string>(chunks.Count, StringComparer.Ordinal);
        var results = new List<SearchResult>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            _ = read.Add(GraphChunkId.Format(chunks[i]));
            results.Add(new SearchResult { Chunk = chunks[i], Score = 1.0 });
        }

        var survivors = Run(results);
        var permitted = new Dictionary<string, TextChunk>(survivors.Count, StringComparer.Ordinal);
        for (var i = 0; i < survivors.Count; i++)
        {
            permitted[GraphChunkId.Format(survivors[i].Chunk)] = survivors[i].Chunk;
        }

        return new CheckedSources(read, permitted);
    }

    /// <summary>Runs every guard over graph-written text, so a redacting guard reaches it too.</summary>
    /// <remarks>
    /// Each text is presented as a chunk carrying its first source chunk's metadata and document, so
    /// a guard keyed on metadata judges it as it judged that source. Access was already decided by
    /// <see cref="CheckSourcesAsync"/>; a guard that drops the text anyway hides the item.
    /// </remarks>
    /// <param name="texts">Each text with the source chunk it is presented as.</param>
    /// <returns>Per input, the text as the guards left it, or <see langword="null"/> when dropped.</returns>
    private string?[] InspectTexts(IReadOnlyList<(string Text, TextChunk Source)> texts)
    {
        var inspected = new string?[texts.Count];
        if (texts.Count == 0)
        {
            return inspected;
        }

        var results = new List<SearchResult>(texts.Count);
        for (var i = 0; i < texts.Count; i++)
        {
            // The index is the identity: guards return copies, so position or reference cannot be used.
            results.Add(new SearchResult
            {
                Chunk = texts[i].Source with { Text = texts[i].Text, ChunkIndex = i },
                Score = 1.0,
            });
        }

        var survivors = Run(results);
        for (var i = 0; i < survivors.Count; i++)
        {
            var index = survivors[i].Chunk.ChunkIndex;
            if (index >= 0 && index < inspected.Length)
            {
                inspected[index] = survivors[i].Chunk.Text;
            }
        }

        return inspected;
    }

    /// <summary>Keeps the items whose sources the guards permit, with their text as the guards left it.</summary>
    /// <typeparam name="T">The kind of graph item.</typeparam>
    /// <param name="items">Candidate items, in the order they should stay in.</param>
    /// <param name="judge">Decides an item's access from its sources, with the source to present its text as.</param>
    /// <param name="text">Reads an item's text.</param>
    /// <param name="withText">Copies an item with its text replaced.</param>
    /// <param name="uncheckable">How many items were left out because nothing could be decided.</param>
    /// <returns>The permitted items whose text the guards also kept.</returns>
    public List<T> Admit<T>(
        IEnumerable<T> items,
        Func<T, (GraphItemAccess Access, TextChunk? Source)> judge,
        Func<T, string> text,
        Func<T, string, T> withText,
        out int uncheckable)
    {
        uncheckable = 0;
        var candidates = new List<T>();
        var texts = new List<(string Text, TextChunk Source)>();
        foreach (var item in items)
        {
            var (access, source) = judge(item);
            uncheckable += access == GraphItemAccess.Uncheckable ? 1 : 0;
            if (access == GraphItemAccess.Permitted && source is not null)
            {
                candidates.Add(item);
                texts.Add((text(item), source));
            }
        }

        var inspected = InspectTexts(texts);
        var kept = new List<T>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (inspected[i] is { } redacted)
            {
                kept.Add(withText(candidates[i], redacted));
            }
        }

        return kept;
    }

    /// <summary>Reports graph items left out because their access could not be checked.</summary>
    /// <param name="search">Which search left them out.</param>
    /// <param name="count">How many.</param>
    public void ReportUncheckable(string search, int count)
    {
        if (count > 0)
        {
            LogUncheckable(_logger, search, count);
        }
    }

    private IReadOnlyList<SearchResult> Run(IReadOnlyList<SearchResult> results)
    {
        for (var i = 0; i < _guards.Length; i++)
        {
            results = _guards[i].Inspect(results);
        }

        return results;
    }

    [LoggerMessage(
        EventId = 1111000001,
        EventName = "graphrag_guard_no_chunk_lookup",
        Level = LogLevel.Warning,
        Message = "Retrieval guards are registered, but the document store {StoreType} cannot read chunks by key (IChunkLookup), so no graph context can be checked against them and none reaches the prompt")]
    private static partial void LogNoChunkLookup(ILogger logger, string storeType);

    [LoggerMessage(
        EventId = 1111000002,
        EventName = "graphrag_guard_uncheckable",
        Level = LogLevel.Warning,
        Message = "GraphRAG {Search} search left out {Count} graph items whose source chunks could not be read, so the retrieval guards could not check them")]
    private static partial void LogUncheckable(ILogger logger, string search, int count);
}
