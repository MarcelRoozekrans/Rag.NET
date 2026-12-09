using Azure;
using Azure.Core.Pipeline;
using Azure.Search.Documents.Models;
using AzureSearchClient = Azure.Search.Documents.SearchClient;
using AzureSearchClientOptions = Azure.Search.Documents.SearchClientOptions;
using DotNet.Testcontainers.Containers;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Xunit;

namespace Rag.NET.AzureAISearch.Tests;

/// <summary>
/// <see cref="AzureAISearchVectorStore"/>'s deletes, run against the Azure AI Search simulator: the
/// tail delete that lets a document be replaced without a window where it is absent (#1211), and
/// both deletes against an index no store has written to yet (#1210).
/// </summary>
/// <remarks>
/// Each store's suite has a test class of this shape, so a divergence between two implementations
/// of one interface member shows up as a difference between two files that should match.
/// </remarks>
[Collection("AzureAISearch")]
public sealed class AzureAISearchDeleteTests : IAsyncLifetime
{
    private readonly IContainer _simulator = SimulatorStart.Build();
    private readonly string _indexName = $"ragnet-del-{Guid.CreateVersion7():N}"[..24];
    private AzureAISearchVectorStore _sut = null!;
    private AzureSearchClient _raw = null!;

    public async ValueTask InitializeAsync()
    {
        await SimulatorStart.StartAsync(_simulator, TestContext.Current.CancellationToken);

        var httpHandler = new HttpClientHandler
        {
#pragma warning disable MA0039 // Do not write your own certificate validation method — intentional for local test simulator
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
#pragma warning restore MA0039
        };

        var endpoint = new Uri($"https://localhost:{_simulator.GetMappedPublicPort(SimulatorStart.HttpsPort)}");
        var credential = new AzureKeyCredential("admin-key-12345");
        var clientOptions = new AzureSearchClientOptions { Transport = new HttpClientTransport(httpHandler) };
        _sut = new AzureAISearchVectorStore(endpoint, _indexName, credential, vectorDimensions: 3, clientOptions: clientOptions);
        _raw = new AzureSearchClient(endpoint, _indexName, credential, clientOptions);
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _simulator.DisposeAsync();
    }

    private static EmbeddedChunk Chunk(string documentId, int chunkIndex) => new()
    {
        Chunk = new TextChunk
        {
            DocumentId = new DocumentId(documentId),
            ChunkIndex = chunkIndex,
            Text = $"{documentId}-{chunkIndex}",
        },
        Embedding = new ReadOnlyMemory<float>([1f, 0f, 0f]),
    };

    private async Task<int[]> StoredIndicesAsync(string documentId)
    {
        var keys = Enumerable.Range(-4, 12).Select(i => new ChunkKey(documentId, i)).ToArray();
        var chunks = await _sut.GetChunksAsync(keys, TestContext.Current.CancellationToken);
        return [.. chunks.Select(c => c.ChunkIndex).Order()];
    }

    [Fact]
    public void TheStoreReportsThatItCanDeleteFromAChunkIndex() =>
        Assert.True(((IVectorStore)_sut).SupportsDeleteFromChunkIndex);

    [Fact]
    public async Task DeletingAWholeDocumentFromAStoreNeverWrittenTo_DeletesNothingWithoutError() =>
        await _sut.DeleteByDocumentIdAsync("doc", TestContext.Current.CancellationToken);

    [Fact]
    public async Task DeletingFromAChunkIndexInAStoreNeverWrittenTo_DeletesNothingWithoutError() =>
        await _sut.DeleteByDocumentIdAsync("doc", 2, TestContext.Current.CancellationToken);

    [Fact]
    public async Task DeletingFromAChunkIndex_RemovesThatIndexAndAbove_AndKeepsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
            [Chunk("doc", -1), Chunk("doc", 0), Chunk("doc", 1), Chunk("doc", 2), Chunk("doc", 3), Chunk("other", 3)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", 2, ct);

        var kept = await StoredIndicesAsync("doc");
        var other = await StoredIndicesAsync("other");
        Assert.Equal(new[] { -1, 0, 1 }, kept);
        Assert.Equal(new[] { 3 }, other);
    }

    /// <summary>
    /// Chunk indices can be negative, graph chunks' are, and the whole-document delete takes those
    /// too.
    /// </summary>
    [Fact]
    public async Task DeletingTheWholeDocument_RemovesNegativeIndicesToo()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", -2), Chunk("doc", 0), Chunk("doc", 1)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", ct);

        Assert.Empty(await StoredIndicesAsync("doc"));
    }

    /// <summary>
    /// Before #517 every record had a random key, so a document written then and stored again
    /// holds a stale copy of each chunk beside the new one. The tail delete removes it too, at any
    /// index, and keeps the chunks below the bound stored under their derived key.
    /// </summary>
    [Fact]
    public async Task DeletingFromAChunkIndex_AlsoRemovesRecordsUnderALegacyKey()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", 0), Chunk("doc", 1)], ct);
        var legacy = new SearchDocument(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = Guid.NewGuid().ToString("N"),
            ["document_id"] = "doc",
            ["chunk_index"] = 0,
            ["text"] = "legacy copy",
            ["embedding"] = new float[] { 1f, 0f, 0f },
        });
        await _raw.IndexDocumentsAsync(IndexDocumentsBatch.Upload([legacy]), cancellationToken: ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);

        await _sut.DeleteByDocumentIdAsync("doc", 1, ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);

        var kept = await StoredIndicesAsync("doc");
        Assert.Equal(new[] { 0 }, kept);
        var remaining = await _raw.SearchAsync<SearchDocument>(
            new Azure.Search.Documents.SearchOptions { Filter = "document_id eq 'doc'", Size = 10 }, ct);
        var texts = new List<string>();
        await foreach (var result in remaining.Value.GetResultsAsync().WithCancellation(ct))
            texts.Add(result.Document.GetString("text"));
        Assert.Equal(["doc-0"], texts);
    }

    [Fact]
    public async Task ANegativeBound_RemovesTheNegativeIndicesAtOrAboveIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", -2), Chunk("doc", -1), Chunk("doc", 0)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", -1, ct);

        var kept = await StoredIndicesAsync("doc");
        Assert.Equal(new[] { -2 }, kept);
    }

    /// <summary>
    /// The chunks are found by a search the service caps at 1,000 results, so a document longer
    /// than that must still lose every chunk above the bound.
    /// </summary>
    [Fact]
    public async Task DeletingFromAChunkIndex_RemovesEveryChunkAboveIt_PastOnePage()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([.. Enumerable.Range(0, 1_050).Select(i => Chunk("long", i))], ct);

        await _sut.DeleteByDocumentIdAsync("long", 1, ct);

        var survivors = await _sut.GetChunksAsync(
            [.. Enumerable.Range(0, 1_050).Select(i => new ChunkKey("long", i))], ct);
        Assert.Equal(0, Assert.Single(survivors).ChunkIndex);
    }

    [Fact]
    public void TheStoreReportsThatItCanDeleteARangeOfChunkIndices() =>
        Assert.True(((IVectorStore)_sut).SupportsDeleteChunkIndexRange);

    [Fact]
    public async Task DeletingARangeInAStoreNeverWrittenTo_DeletesNothingWithoutError() =>
        await _sut.DeleteByDocumentIdAsync("doc", -3, -2, TestContext.Current.CancellationToken);

    /// <summary>
    /// The trims around a new version (#1213): below a graph chunk set's lowest index, and above a
    /// document's highest. Both bounds are included, and every other index stays.
    /// </summary>
    [Fact]
    public async Task DeletingARange_RemovesTheIndicesBetweenTheBounds_AndKeepsTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync(
            [Chunk("doc", -4), Chunk("doc", -3), Chunk("doc", -2), Chunk("doc", -1), Chunk("doc", 0), Chunk("doc", 1),
                Chunk("doc", 2), Chunk("other", -3)], ct);

        await _sut.DeleteByDocumentIdAsync("doc", int.MinValue, -3, ct);
        await _sut.DeleteByDocumentIdAsync("doc", 2, int.MaxValue, ct);

        var kept = await StoredIndicesAsync("doc");
        var other = await StoredIndicesAsync("other");
        Assert.Equal(new[] { -2, -1, 0, 1 }, kept);
        Assert.Equal(new[] { -3 }, other);
    }

    [Fact]
    public async Task DeletingARangeWhoseBoundsAreReversed_Throws() =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => _sut.DeleteByDocumentIdAsync("doc", 1, 0, TestContext.Current.CancellationToken));

    /// <summary>The range delete removes the legacy copy too, at any index, as the tail delete does.</summary>
    [Fact]
    public async Task DeletingARange_AlsoRemovesRecordsUnderALegacyKey()
    {
        var ct = TestContext.Current.CancellationToken;
        await _sut.StoreAsync([Chunk("doc", 0), Chunk("doc", 1)], ct);
        var legacy = new SearchDocument(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["id"] = Guid.NewGuid().ToString("N"),
            ["document_id"] = "doc",
            ["chunk_index"] = 0,
            ["text"] = "legacy copy",
            ["embedding"] = new float[] { 1f, 0f, 0f },
        });
        await _raw.IndexDocumentsAsync(IndexDocumentsBatch.Upload([legacy]), cancellationToken: ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);

        await _sut.DeleteByDocumentIdAsync("doc", 1, 1, ct);
        await Task.Delay(TimeSpan.FromSeconds(2), ct);

        var kept = await StoredIndicesAsync("doc");
        Assert.Equal(new[] { 0 }, kept);
        var remaining = await _raw.SearchAsync<SearchDocument>(
            new Azure.Search.Documents.SearchOptions { Filter = "document_id eq 'doc'", Size = 10 }, ct);
        var texts = new List<string>();
        await foreach (var result in remaining.Value.GetResultsAsync().WithCancellation(ct))
            texts.Add(result.Document.GetString("text"));
        Assert.Equal(["doc-0"], texts);
    }
}
