using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Search;
using Xunit;

namespace Rag.NET.Tests.Search;

/// <summary>
/// Covers <see cref="InMemoryBm25Index"/> as an <see cref="IChunkMetadataWritable"/> and an
/// <see cref="IChunkMetadataCountable"/> (#1166): a keyword hit must carry the metadata the vector
/// store's copy was tagged with.
/// </summary>
public sealed class InMemoryBm25IndexMetadataWriteTests
{
    private static InMemoryBm25Index Index()
    {
        var index = new InMemoryBm25Index();
        index.Add(Chunk("a", 0, ("provider_id", "wiki")));
        index.Add(Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")));
        index.Add(Chunk("b", 0, ("provider_id", "mail")));
        return index;
    }

    private static TextChunk Chunk(string docId, int index, params (string Key, string Value)[] metadata)
    {
        var dict = new Dictionary<string, MetadataValue>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
            dict[key] = value;
        return new TextChunk { Text = "policy text", DocumentId = new DocumentId(docId), ChunkIndex = index, Metadata = dict };
    }

    private static Dictionary<string, MetadataValue> Filter(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    private static TextChunk Hit(InMemoryBm25Index index, string docId, int chunkIndex) =>
        index.Search("policy", 10).Single(h => string.Equals(h.chunk.DocumentId.Value, docId, StringComparison.Ordinal) && h.chunk.ChunkIndex == chunkIndex).chunk;

    [Fact]
    public void ImplementsBothCapabilities()
    {
        using var index = new InMemoryBm25Index();

        Assert.True(((IChunkMetadataWritable)index).SupportsMetadataWrite);
        Assert.True(((IChunkMetadataCountable)index).SupportsMetadataCount);
    }

    [Fact]
    public async Task Set_FillsOnlyChunksWithoutTheKey_AndKeepsTheirOtherMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();

        var changed = await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.Equal(2, changed);
        Assert.Equal("hr", Hit(index, "a", 0).Metadata["allowed_roles"]);
        Assert.Equal("wiki", Hit(index, "a", 0).Metadata["provider_id"]);
        Assert.Equal("sales", Hit(index, "a", 1).Metadata["allowed_roles"]);
        Assert.Equal("hr", Hit(index, "b", 0).Metadata["allowed_roles"]);
    }

    [Fact]
    public async Task Set_WithOverwrite_ReplacesADifferentValueButNotAnEqualOne()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();

        Assert.Equal(3, await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));
        Assert.Equal("hr", Hit(index, "a", 1).Metadata["allowed_roles"]);
        Assert.Equal(0, await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: true, ct));
    }

    [Fact]
    public async Task Set_AppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();

        var changed = await index.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "mail"), overwrite: false, ct);

        Assert.Equal(1, changed);
        Assert.False(Hit(index, "a", 0).Metadata.ContainsKey("allowed_roles"));
        Assert.Equal("hr", Hit(index, "b", 0).Metadata["allowed_roles"]);
    }

    [Fact]
    public async Task Set_NeverMutatesTheChunkTheCallerIndexed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = new InMemoryBm25Index();
        var original = Chunk("a", 0);
        index.Add(original);

        await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.False(original.Metadata.ContainsKey("allowed_roles"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CountToSet_PredictsWhatTheWriteThenChanges_AndChangesNothing(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();

        var predicted = await index.CountChunksToSetAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), overwrite, ct);

        Assert.Equal(2, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(predicted, await index.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), overwrite, ct));
    }

    [Fact]
    public async Task Search_FilteredOnTheNewValue_FindsTheTaggedChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();

        await index.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), overwrite: false, ct);

        var hits = index.Search("policy", 10, Filter("allowed_roles", "hr"));
        var hit = Assert.Single(hits);
        Assert.Equal(("a", 0), (hit.chunk.DocumentId.Value, hit.chunk.ChunkIndex));
    }

    [Fact]
    public async Task CountMissingKey_CountsOnlyChunksWithoutTheKey_AndAppliesTheFilter()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();

        Assert.Equal(2, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(1, await index.CountChunksMissingKeyAsync("allowed_roles", Filter("provider_id", "wiki"), ct));
        Assert.Equal(0, await index.CountChunksMissingKeyAsync("provider_id", null, ct));
    }

    [Fact]
    public async Task Remove_AfterTheWrite_StillRemovesTheTaggedChunks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();
        await index.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        index.Remove("a");

        Assert.Equal("b", Assert.Single(index.Search("policy", 10)).chunk.DocumentId.Value);
    }

    [Fact]
    public async Task GetValues_ReturnsEveryChunkWithItsValueOrNone()
    {
        using var index = Index();

        var values = await index.GetChunkMetadataValuesAsync("allowed_roles", TestContext.Current.CancellationToken);

        Assert.Equal(3, values.Count);
        Assert.Contains((new ChunkKey("a", 0), (MetadataValue?)null), values);
        Assert.Contains((new ChunkKey("a", 1), (MetadataValue?)"sales"), values);
        Assert.Contains((new ChunkKey("b", 0), (MetadataValue?)null), values);
    }

    [Fact]
    public async Task SetValues_SetsOrRemovesEachNamedChunk_SkipsAnUnchangedOne_AndLeavesTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();
        var values = new Dictionary<ChunkKey, MetadataValue?>
        {
            [new ChunkKey("a", 0)] = "hr",
            [new ChunkKey("a", 1)] = null,
            [new ChunkKey("z", 9)] = "hr",
            [new ChunkKey("b", 0)] = null,
        };

        Assert.Equal(2, await index.SetChunkMetadataValuesAsync("allowed_roles", values, ct));
        Assert.Equal("hr", Hit(index, "a", 0).Metadata["allowed_roles"]);
        Assert.Equal("wiki", Hit(index, "a", 0).Metadata["provider_id"]);
        Assert.False(Hit(index, "a", 1).Metadata.ContainsKey("allowed_roles"));
        Assert.False(Hit(index, "b", 0).Metadata.ContainsKey("allowed_roles"));
        Assert.True(((IChunkMetadataSyncable)index).SupportsMetadataSync);
    }
}
