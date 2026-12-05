using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Search;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Cli.Tests;

/// <summary>
/// Covers <see cref="TagCommand"/>: turning the parsed command line into a request, and running it
/// against a real in-memory store, no host and no launched process.
/// </summary>
public sealed class TagCommandTests
{
    private static TagCommand.Request Request(params string[] args)
    {
        Assert.True(
            TagCommand.TryCreateRequest(CliArguments.Parse(["tag", .. args]), out var request, out var error),
            error);
        return request!;
    }

    private static string Error(params string[] args)
    {
        Assert.False(TagCommand.TryCreateRequest(CliArguments.Parse(["tag", .. args]), out _, out var error));
        return error!;
    }

    private static async Task<InMemoryVectorStore> StoreAsync(CancellationToken ct)
    {
        var store = new InMemoryVectorStore();
        await store.StoreAsync(
        [
            Chunk("a", 0, ("provider_id", "wiki")),
            Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")),
            Chunk("b", 0, ("provider_id", "mail")),
        ], ct);
        return store;
    }

    private static EmbeddedChunk Chunk(string docId, int index, params (string Key, string Value)[] metadata)
    {
        var dict = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
            dict[key] = value;
        return new EmbeddedChunk
        {
            Chunk = new TextChunk { Text = "t", DocumentId = new DocumentId(docId), ChunkIndex = index, Metadata = dict },
            Embedding = new float[] { 1f, 0f },
        };
    }

    [Fact]
    public void TryCreateRequest_ReadsTheAssignmentTheFilterAndTheFlags()
    {
        var request = Request("allowed_roles=hr", "--where", "provider_id=wiki", "--where", "file_name=a=b.md",
            "--overwrite", "--dry-run");

        Assert.Equal("allowed_roles", request.Key);
        Assert.Equal("hr", request.Value);
        Assert.Equal("wiki", request.Where["provider_id"]);
        Assert.Equal("a=b.md", request.Where["file_name"]);
        Assert.True(request.Overwrite);
        Assert.True(request.DryRun);
    }

    [Fact]
    public void TryCreateRequest_NormalisesTheRoleList()
    {
        Assert.Equal("hr,finance", Request("allowed_roles= hr ,,finance").Value);
    }

    [Theory]
    [InlineData("UNTRUSTED", "untrusted")]
    [InlineData("external", "external")]
    [InlineData("Internal", "internal")]
    public void TryCreateRequest_AcceptsTheThreeTrustLevels(string given, string stored)
    {
        Assert.Equal(stored, Request($"trust_level={given}").Value);
    }

    [Fact]
    public void TryCreateRequest_RejectsAnyOtherKey()
    {
        var error = Error("document_id=x");

        Assert.Contains("allowed_roles", error, StringComparison.Ordinal);
        Assert.Contains("trust_level", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("trust_level=trusted")]
    [InlineData("allowed_roles=")]
    [InlineData("allowed_roles= , ")]
    [InlineData("allowed_roles")]
    [InlineData("=hr")]
    public void TryCreateRequest_RejectsAMalformedAssignment(string assignment)
    {
        Assert.False(string.IsNullOrWhiteSpace(Error(assignment)));
    }

    [Theory]
    [InlineData("provider_id")]
    [InlineData("=wiki")]
    [InlineData("provider_id=")]
    public void TryCreateRequest_RejectsAMalformedWhere(string where)
    {
        Assert.Contains("--where", Error("allowed_roles=hr", "--where", where), StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreateRequest_RejectsTheSameWhereKeyTwice()
    {
        Assert.Contains("provider_id", Error("allowed_roles=hr", "--where", "provider_id=a", "--where", "provider_id=b"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreateRequest_RejectsMoreThanOneAssignment()
    {
        Assert.False(string.IsNullOrWhiteSpace(Error("allowed_roles=hr", "trust_level=external")));
        Assert.False(string.IsNullOrWhiteSpace(Error("allowed_roles=hr", "--where")));
    }

    [Fact]
    public async Task RunAsync_DryRun_CountsAndChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);

        var outcome = await TagCommand.RunAsync(store, Request("allowed_roles=hr", "--where", "provider_id=wiki", "--dry-run"), ct);

        Assert.True(outcome.DryRun);
        Assert.Equal(1, outcome.Chunks);
        Assert.Equal(2, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task RunAsync_WritesAndReportsTheChunksChanged()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);

        var outcome = await TagCommand.RunAsync(store, Request("allowed_roles=hr", "--where", "provider_id=wiki", "--overwrite"), ct);

        Assert.False(outcome.DryRun);
        Assert.Equal(2, outcome.Chunks);
        Assert.Equal("allowed_roles", outcome.Key);
        Assert.Equal("hr", outcome.Value);
        Assert.Equal("wiki", outcome.Where["provider_id"]);
        Assert.Equal(1, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task RunAsync_StoreWithoutTheCapability_ThrowsNamingTheStoreAndTheCapability()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TagCommand.RunAsync(new PlainStore(), Request("allowed_roles=hr"), TestContext.Current.CancellationToken));

        Assert.Contains(nameof(PlainStore), ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IChunkMetadataWritable), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ThroughTheTagger_TagsTheStoreAndTheKeywordIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new InMemoryBm25Index();
        index.Add(new TextChunk { Text = "t", DocumentId = new DocumentId("a"), ChunkIndex = 0 });

        var outcome = await TagCommand.RunAsync(new ChunkMetadataTagger(store, index), Request("allowed_roles=hr"), ct);

        Assert.Equal(2, outcome.Chunks);
        Assert.Equal(0, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(0, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task RunAsync_ThroughTheTagger_DryRunChangesNeitherCopy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new InMemoryBm25Index();
        index.Add(new TextChunk { Text = "t", DocumentId = new DocumentId("a"), ChunkIndex = 0 });

        var outcome = await TagCommand.RunAsync(new ChunkMetadataTagger(store, index), Request("allowed_roles=hr", "--dry-run"), ct);

        Assert.Equal(2, outcome.Chunks);
        Assert.Equal(2, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(1, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    private sealed class PlainStore : IVectorStore
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResult>>([]);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
