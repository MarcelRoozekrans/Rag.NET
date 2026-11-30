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

    /// <summary>Runs every guard over graph-written text, once under each of its sources.</summary>
    /// <remarks>
    /// <para>
    /// Each inspection presents the text as one source chunk, with that chunk's own document, index
    /// and metadata, so a guard keyed on any of them applies that source's policy. Every source is
    /// inspected on its own, with none skipped as a repeat.
    /// </para>
    /// <para>
    /// <b>Drops are decided on the original text,</b> under every source, so whether an item is
    /// dropped does not depend on the order of its sources or on what another source's guard
    /// already redacted. <b>Redactions then chain,</b> source by source, so every redaction any
    /// source requires is kept. A guard that drops the text in either pass hides the item.
    /// </para>
    /// <para>
    /// One guard run per source per pass, each over a single chunk. Guards are synchronous and run
    /// in memory, and a single-chunk call is the only way to keep each source's own identity.
    /// </para>
    /// </remarks>
    /// <param name="texts">Each text with the sources it was written from; every list is non-empty.</param>
    /// <returns>Per input, the text as the guards left it, or <see langword="null"/> when dropped.</returns>
    private string?[] InspectTexts(IReadOnlyList<(string Text, IReadOnlyList<TextChunk> Sources)> texts)
    {
        var inspected = new string?[texts.Count];
        for (var i = 0; i < texts.Count; i++)
        {
            var (text, sources) = texts[i];
            if (!SurvivesEverySource(sources, text))
            {
                continue;
            }

            string? current = text;
            for (var k = 0; k < sources.Count && current is not null; k++)
            {
                current = Present(sources[k], current);
            }

            inspected[i] = current;
        }

        return inspected;
    }

    /// <summary>Whether no guard drops the original text under any of its sources.</summary>
    /// <param name="sources">The text's sources.</param>
    /// <param name="text">The original text.</param>
    /// <returns><see langword="true"/> when every inspection kept it.</returns>
    private bool SurvivesEverySource(IReadOnlyList<TextChunk> sources, string text)
    {
        for (var k = 0; k < sources.Count; k++)
        {
            if (Present(sources[k], text) is null)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Runs every guard over one text presented as one source chunk.</summary>
    /// <param name="source">The source the text is presented as.</param>
    /// <param name="text">The text.</param>
    /// <returns>The text as the guards left it, or <see langword="null"/> when a guard dropped it.</returns>
    private string? Present(TextChunk source, string text)
    {
        var survivors = Run([new SearchResult { Chunk = source with { Text = text }, Score = 1.0 }]);
        return survivors.Count > 0 ? survivors[0].Chunk.Text : null;
    }

    /// <summary>Keeps the items whose sources the guards permit, with their text as the guards left it.</summary>
    /// <typeparam name="T">The kind of graph item.</typeparam>
    /// <param name="items">Candidate items, in the order they should stay in.</param>
    /// <param name="judge">Decides an item's access, with every source its text was written from.</param>
    /// <param name="text">Reads an item's text.</param>
    /// <param name="withText">Copies an item with its text replaced.</param>
    /// <param name="uncheckable">How many items were left out because nothing could be decided.</param>
    /// <returns>The permitted items whose text the guards also kept.</returns>
    public List<T> Admit<T>(
        IEnumerable<T> items,
        Func<T, (GraphItemAccess Access, IReadOnlyList<TextChunk> Sources)> judge,
        Func<T, string> text,
        Func<T, string, T> withText,
        out int uncheckable)
    {
        uncheckable = 0;
        var candidates = new List<T>();
        var texts = new List<(string Text, IReadOnlyList<TextChunk> Sources)>();
        foreach (var item in items)
        {
            var (access, sources) = judge(item);
            uncheckable += access == GraphItemAccess.Uncheckable ? 1 : 0;
            if (access == GraphItemAccess.Permitted && sources.Count > 0)
            {
                candidates.Add(item);
                texts.Add((text(item), sources));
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
