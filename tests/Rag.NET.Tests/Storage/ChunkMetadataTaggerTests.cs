using Microsoft.Extensions.DependencyInjection;
using Rag.NET.Abstractions;
using Rag.NET.DependencyInjection;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Search;
using Rag.NET.Storage;
using Xunit;

namespace Rag.NET.Tests.Storage;

/// <summary>
/// Covers <see cref="ChunkMetadataTagger"/> (#1166): the vector store and the keyword index each
/// keep a copy of a chunk's metadata, and tagging one without the other leaves keyword hits
/// untagged.
/// </summary>
public sealed class ChunkMetadataTaggerTests
{
    private static async Task<InMemoryVectorStore> StoreAsync(CancellationToken ct)
    {
        var store = new InMemoryVectorStore();
        await store.StoreAsync(
        [
            Embedded(Chunk("a", 0, ("provider_id", "wiki"))),
            Embedded(Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales"))),
            Embedded(Chunk("b", 0, ("provider_id", "mail"))),
        ], ct);
        return store;
    }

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

    private static EmbeddedChunk Embedded(TextChunk chunk) => new() { Chunk = chunk, Embedding = new float[] { 1f, 0f } };

    private static Dictionary<string, MetadataValue> Filter(string key, string value) =>
        new(StringComparer.Ordinal) { [key] = value };

    [Fact]
    public async Task Set_TagsTheStoreAndTheIndexTogether_AndReturnsBothCounts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        var tagger = new ChunkMetadataTagger(store, index);

        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "wiki"), overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(1, 1), result);
        Assert.Equal(1, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(1, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Count_CountsBothCopies_AndChangesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        index.Add(Chunk("c", 0));
        var tagger = new ChunkMetadataTagger(store, index);

        var result = await tagger.CountChunksToSetAsync("allowed_roles", "hr", null, overwrite: true, ct);

        // c:0 is in the index only, so the store has no value for it to follow.
        Assert.Equal(new ChunkMetadataTagResult(3, 3), result);
        Assert.Equal(2, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(3, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_WhenTheIndexCannotWrite_ThrowsBeforeTaggingTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new PlainIndex();
        var tagger = new ChunkMetadataTagger(store, index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(PlainIndex), ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IChunkMetadataSyncable), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_WhenTheStoreCannotWrite_ThrowsBeforeTaggingTheIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        using var index = Index();
        var tagger = new ChunkMetadataTagger(new PlainStore(), index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(PlainStore), ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IChunkMetadataWritable), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Count_WhenACopyCannotWrite_Throws()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new PlainIndex();

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            new ChunkMetadataTagger(store, index).CountChunksToSetAsync("allowed_roles", "hr", null, overwrite: false, ct));
    }

    [Fact]
    public async Task Set_RepeatedAfterTheIndexWriteFailed_CompletesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new FailingOnceIndex();
        index.Add(Chunk("a", 0, ("provider_id", "wiki")));
        index.Add(Chunk("b", 0, ("provider_id", "mail")));
        var tagger = new ChunkMetadataTagger(store, index);

        await Assert.ThrowsAsync<IOException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));
        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(0, 2), result);
        Assert.Equal(0, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(0, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_WhenTheStoreKeepsADifferentValue_TheIndexFollowsTheStore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        await index.SetChunkMetadataAsync("allowed_roles", "finance", Filter("provider_id", "mail"), overwrite: false, ct);
        var tagger = new ChunkMetadataTagger(store, index);

        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        // The store fills a:0 and b:0 and keeps sales on a:1; the index copies all three values,
        // so b:0 loses the finance only the index held.
        Assert.Equal(new ChunkMetadataTagResult(2, 2), result);
        var values = (await index.GetChunkMetadataValuesAsync("allowed_roles", ct)).ToDictionary(e => e.Key, e => e.Value);
        Assert.Equal("hr", values[new ChunkKey("a", 0)]);
        Assert.Equal("sales", values[new ChunkKey("a", 1)]);
        Assert.Equal("hr", values[new ChunkKey("b", 0)]);
    }

    [Fact]
    public async Task Set_AppliesTheFilterToTheStoreCopy_AndLeavesOtherIndexChunksAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        var tagger = new ChunkMetadataTagger(store, index);

        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "mail"), overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(1, 1), result);
        var values = (await index.GetChunkMetadataValuesAsync("allowed_roles", ct)).ToDictionary(e => e.Key, e => e.Value);
        Assert.Null(values[new ChunkKey("a", 0)]);
        Assert.Equal("hr", values[new ChunkKey("b", 0)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Count_PredictsWhatTheSetThenChanges(bool overwrite)
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        await index.SetChunkMetadataAsync("allowed_roles", "finance", Filter("provider_id", "mail"), overwrite: false, ct);
        var tagger = new ChunkMetadataTagger(store, index);

        var predicted = await tagger.CountChunksToSetAsync("allowed_roles", "hr", null, overwrite, ct);

        Assert.Equal(predicted, await tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite, ct));
    }

    [Fact]
    public async Task Set_WhenTheStoreCannotLookUpChunks_ThrowsBeforeWritingEither()
    {
        var ct = TestContext.Current.CancellationToken;
        using var inner = await StoreAsync(ct);
        using var index = Index();
        var tagger = new ChunkMetadataTagger(new WriteOnlyStore(inner), index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(WriteOnlyStore), ex.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IChunkLookup), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await inner.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(2, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_WithAFilterOnTheOverwrittenKey_StillUpdatesTheIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        var tagger = new ChunkMetadataTagger(store, index);

        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", Filter("allowed_roles", "sales"), overwrite: true, ct);

        Assert.Equal(new ChunkMetadataTagResult(1, 1), result);
        Assert.Equal("hr", await IndexValueAsync(index, "a", 1, ct));
    }

    [Fact]
    public async Task Set_RepeatedAfterAFailedIndexWrite_WithAFilterOnTheOverwrittenKey_CompletesIt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new FailingOnceIndex();
        index.Add(Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")));
        var tagger = new ChunkMetadataTagger(store, index);
        var filter = Filter("allowed_roles", "sales");

        await Assert.ThrowsAsync<IOException>(() => tagger.SetChunkMetadataAsync("allowed_roles", "hr", filter, overwrite: true, ct));
        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", filter, overwrite: true, ct);

        Assert.Equal(new ChunkMetadataTagResult(0, 1), result);
        Assert.Equal(0, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Single(index.Search("policy", 10, Filter("allowed_roles", "hr")));
    }

    [Fact]
    public async Task Set_WhenOnlyTheIndexHoldsTheKey_RemovesItFromTheIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreAsync([Embedded(Chunk("a", 0, ("provider_id", "wiki")))], ct);
        using var index = new InMemoryBm25Index();
        index.Add(Chunk("a", 0, ("provider_id", "wiki"), ("allowed_roles", "sales")));
        var tagger = new ChunkMetadataTagger(store, index);

        var predicted = await tagger.CountChunksToSetAsync("allowed_roles", "hr", Filter("provider_id", "mail"), overwrite: false, ct);
        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "mail"), overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(0, 1), result);
        Assert.Equal(predicted, result);
        Assert.Null(await IndexValueAsync(index, "a", 0, ct));
    }

    [Fact]
    public async Task Set_WithDuplicateIndexEntriesForAChunk_UpdatesEveryEntry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new InMemoryBm25Index();
        index.Add(Chunk("a", 1, ("provider_id", "wiki"), ("allowed_roles", "sales")));
        index.Add(Chunk("a", 1, ("provider_id", "wiki")));
        var tagger = new ChunkMetadataTagger(store, index);

        var predicted = await tagger.CountChunksToSetAsync("allowed_roles", "hr", Filter("provider_id", "none"), overwrite: false, ct);
        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", Filter("provider_id", "none"), overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(0, 1), result);
        Assert.Equal(predicted, result);
        Assert.Equal(0, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_OnAChunkStoredSparseOnly_UpdatesTheIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new InMemoryVectorStore();
        await store.StoreSparseAsync(
            [(Embedded(Chunk("s", 0, ("provider_id", "wiki"))), new SparseVector { Indices = new[] { 1 }, Values = new[] { 1f } })],
            ct);
        using var index = new InMemoryBm25Index();
        index.Add(Chunk("s", 0, ("provider_id", "wiki")));
        var tagger = new ChunkMetadataTagger(store, index);

        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(1, 1), result);
        Assert.Equal("hr", await IndexValueAsync(index, "s", 0, ct));
    }

    [Fact]
    public async Task Set_OnAFederationWithAMemberThatCannotLookUp_ThrowsBeforeWritingEither()
    {
        var ct = TestContext.Current.CancellationToken;
        using var first = await StoreAsync(ct);
        using var inner = new InMemoryVectorStore();
        var federated = new FederatedVectorStore([first, new WriteOnlyStore(inner)], new FederatedStoreOptions());
        using var index = Index();
        var tagger = new ChunkMetadataTagger(federated, index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(IChunkLookup), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await first.CountChunksMissingKeyAsync("allowed_roles", null, ct));
        Assert.Equal(2, await index.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_OnADecoratedFederationWithAMemberThatCannotLookUp_ThrowsBeforeWritingEither()
    {
        var ct = TestContext.Current.CancellationToken;
        using var first = await StoreAsync(ct);
        using var inner = new InMemoryVectorStore();
        var federated = new FederatedVectorStore([first, new WriteOnlyStore(inner)], new FederatedStoreOptions());
        var resilient = Rag.NET.Resilience.ResilientVectorStore.Create(federated, Polly.ResiliencePipeline.Empty);
        using var index = Index();
        var tagger = new ChunkMetadataTagger(resilient, index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(IChunkLookup), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await first.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_OnANestedFederationWithAMemberThatCannotLookUp_ThrowsBeforeWritingEither()
    {
        var ct = TestContext.Current.CancellationToken;
        using var first = await StoreAsync(ct);
        using var other = new InMemoryVectorStore();
        using var inner = new InMemoryVectorStore();
        var nested = new FederatedVectorStore([other, new WriteOnlyStore(inner)], new FederatedStoreOptions());
        var outer = new FederatedVectorStore([first, nested], new FederatedStoreOptions());
        using var index = Index();
        var tagger = new ChunkMetadataTagger(outer, index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(IChunkLookup), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await first.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_OnADecoratedFederationThatCanLookUpEverywhere_TagsBothCopies()
    {
        var ct = TestContext.Current.CancellationToken;
        using var first = await StoreAsync(ct);
        using var second = new InMemoryVectorStore();
        var federated = new FederatedVectorStore([first, second], new FederatedStoreOptions());
        var resilient = Rag.NET.Resilience.ResilientVectorStore.Create(federated, Polly.ResiliencePipeline.Empty);
        using var index = Index();

        var result = await new ChunkMetadataTagger(resilient, index).SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(2, 2), result);
    }

    [Fact]
    public async Task Set_OnACustomDecoratorOverAFederationWithAMemberThatCannotLookUp_ThrowsBeforeWritingEither()
    {
        var ct = TestContext.Current.CancellationToken;
        using var first = await StoreAsync(ct);
        using var inner = new InMemoryVectorStore();
        var federated = new FederatedVectorStore([first, new WriteOnlyStore(inner)], new FederatedStoreOptions());
        using var index = Index();
        var tagger = new ChunkMetadataTagger(new AnsweringDecorator(federated), index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(IChunkLookup), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await first.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_OnACustomDecoratorThatDoesNotAnswerCompleteness_ThrowsBeforeWritingEither()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        var tagger = new ChunkMetadataTagger(new ForwardingDecorator(store), index);

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct));

        Assert.Contains(nameof(IChunkLookup.SupportsLookupOfEveryChunk), ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task Set_OnACustomDecoratorThatForwardsCompleteness_TagsBothCopies()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = Index();
        var tagger = new ChunkMetadataTagger(new AnsweringDecorator(store), index);

        var result = await tagger.SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(2, 2), result);
    }

    [Fact]
    public void SupportsLookupOfEveryChunk_DefaultsToSupportsChunkLookup_ForAStoreThatIsNotADecorator()
    {
        using var store = new InMemoryVectorStore();

        Assert.True(((IChunkLookup)store).SupportsLookupOfEveryChunk);
    }

    private static async Task<MetadataValue?> IndexValueAsync(
        IChunkMetadataSyncable index, string docId, int chunkIndex, CancellationToken ct) =>
        (await index.GetChunkMetadataValuesAsync("allowed_roles", ct)).Single(e => e.Key == new ChunkKey(docId, chunkIndex)).Value;

    [Fact]
    public async Task Set_WithNoIndex_TagsTheStoreAlone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);

        var result = await new ChunkMetadataTagger(store).SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(2, null), result);
        Assert.Equal(0, await store.CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task AddRagNet_RegistersATaggerOverTheRegisteredStoreAndIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        var services = new ServiceCollection();
        services.AddSingleton<IVectorStore>(store);
        services.AddRagNet();
        await using var provider = services.BuildServiceProvider();
        var index = provider.GetRequiredService<IBm25Index>();
        index.Add(Chunk("a", 0));

        var result = await provider.GetRequiredService<ChunkMetadataTagger>()
            .SetChunkMetadataAsync("allowed_roles", "hr", null, overwrite: false, ct);

        Assert.Equal(new ChunkMetadataTagResult(2, 1), result);
        Assert.Equal(0, await ((IChunkMetadataCountable)index).CountChunksMissingKeyAsync("allowed_roles", null, ct));
    }

    [Fact]
    public async Task OverlappingSets_LeaveBothCopiesWithTheSameValue()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = await StoreAsync(ct);
        using var index = new GatedIndex();
        index.Add(Chunk("a", 0, ("provider_id", "wiki")));
        var tagger = new ChunkMetadataTagger(store, index);
        var filter = Filter("provider_id", "wiki");

        var first = tagger.SetChunkMetadataAsync("allowed_roles", "hr", filter, overwrite: true, ct);
        await index.FirstWriteStarted.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var second = tagger.SetChunkMetadataAsync("allowed_roles", "finance", filter, overwrite: true, ct);
        _ = await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(200), ct));
        index.ReleaseFirstWrite();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, await store.CountChunksToSetAsync("allowed_roles", "finance", filter, overwrite: true, ct));
        Assert.Equal(0, await index.CountChunksToSetAsync("allowed_roles", "finance", filter, overwrite: true, ct));
    }

    // Holds its first write until released, after the tagger has already written the store.
    private sealed class GatedIndex : IBm25Index, IChunkMetadataSyncable
    {
        private readonly InMemoryBm25Index _inner = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        public Task FirstWriteStarted => _started.Task;

        public void ReleaseFirstWrite() => _release.SetResult();

        public int Add(TextChunk chunk) => _inner.Add(chunk);

        public void Remove(string documentId) => _inner.Remove(documentId);

        public IReadOnlyList<(TextChunk chunk, double score)> Search(
            string query, int topK, IDictionary<string, MetadataValue>? metadataFilter = null) =>
            _inner.Search(query, topK, metadataFilter);

        public Task ClearAsync(CancellationToken cancellationToken = default) => _inner.ClearAsync(cancellationToken);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<(ChunkKey Key, MetadataValue? Value)>> GetChunkMetadataValuesAsync(
            string key, CancellationToken cancellationToken = default) =>
            _inner.GetChunkMetadataValuesAsync(key, cancellationToken);

        public Task<long> CountChunksToSetAsync(
            string key, MetadataValue value, IDictionary<string, MetadataValue>? filter, bool overwrite,
            CancellationToken cancellationToken = default) =>
            _inner.CountChunksToSetAsync(key, value, filter, overwrite, cancellationToken);

        public async Task<long> SetChunkMetadataValuesAsync(
            string key, IReadOnlyDictionary<ChunkKey, MetadataValue?> values, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                _started.SetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return await _inner.SetChunkMetadataValuesAsync(key, values, cancellationToken);
        }

        public void Dispose() => _inner.Dispose();

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class FailingOnceIndex : IBm25Index, IChunkMetadataSyncable, IChunkMetadataCountable
    {
        private readonly InMemoryBm25Index _inner = new();
        private bool _failed;

        public int Add(TextChunk chunk) => _inner.Add(chunk);

        public void Remove(string documentId) => _inner.Remove(documentId);

        public IReadOnlyList<(TextChunk chunk, double score)> Search(
            string query, int topK, IDictionary<string, MetadataValue>? metadataFilter = null) =>
            _inner.Search(query, topK, metadataFilter);

        public Task ClearAsync(CancellationToken cancellationToken = default) => _inner.ClearAsync(cancellationToken);

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<long> CountChunksMissingKeyAsync(
            string key, IDictionary<string, MetadataValue>? filter, CancellationToken cancellationToken = default) =>
            _inner.CountChunksMissingKeyAsync(key, filter, cancellationToken);

        public Task<IReadOnlyList<(ChunkKey Key, MetadataValue? Value)>> GetChunkMetadataValuesAsync(
            string key, CancellationToken cancellationToken = default) =>
            _inner.GetChunkMetadataValuesAsync(key, cancellationToken);

        public Task<long> SetChunkMetadataValuesAsync(
            string key, IReadOnlyDictionary<ChunkKey, MetadataValue?> values, CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("disk full");
            }

            return _inner.SetChunkMetadataValuesAsync(key, values, cancellationToken);
        }

        public void Dispose() => _inner.Dispose();

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class PlainIndex : IBm25Index
    {
        public int Add(TextChunk chunk) => 0;

        public void Remove(string documentId)
        {
        }

        public IReadOnlyList<(TextChunk chunk, double score)> Search(
            string query, int topK, IDictionary<string, MetadataValue>? metadataFilter = null) => [];

        public Task ClearAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Can write but not look chunks up, so the tagger cannot read the values the index must follow.
    private sealed class WriteOnlyStore(InMemoryVectorStore inner) : IVectorStore, IChunkMetadataWritable
    {
        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            inner.StoreAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

        public Task<long> CountChunksToSetAsync(
            string key, MetadataValue value, IDictionary<string, MetadataValue>? filter, bool overwrite,
            CancellationToken cancellationToken = default) =>
            inner.CountChunksToSetAsync(key, value, filter, overwrite, cancellationToken);

        public Task<long> SetChunkMetadataAsync(
            string key, MetadataValue value, IDictionary<string, MetadataValue>? filter, bool overwrite,
            CancellationToken cancellationToken = default) =>
            inner.SetChunkMetadataAsync(key, value, filter, overwrite, cancellationToken);
    }

    // A third-party decorator written before SupportsLookupOfEveryChunk existed: it forwards the
    // store, lookup and write, and takes the interface's default for completeness.
    private class ForwardingDecorator(IVectorStore inner)
        : IVectorStore, IChunkLookup, IChunkMetadataWritable, IVectorStoreDecorator
    {
        protected IVectorStore Inner => inner;

        public Type InnerStoreType => inner.GetType();

        public bool SupportsChunkLookup => inner is IChunkLookup { SupportsChunkLookup: true };

        public Task StoreAsync(IReadOnlyList<EmbeddedChunk> chunks, CancellationToken cancellationToken = default) =>
            inner.StoreAsync(chunks, cancellationToken);

        public Task<IReadOnlyList<SearchResult>> SearchAsync(
            ReadOnlyMemory<float> queryEmbedding, SearchOptions options, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(queryEmbedding, options, cancellationToken);

        public Task DeleteByDocumentIdAsync(string documentId, CancellationToken cancellationToken = default) =>
            inner.DeleteByDocumentIdAsync(documentId, cancellationToken);

        public Task<IReadOnlyList<TextChunk>> GetChunksAsync(IReadOnlyList<ChunkKey> keys, CancellationToken cancellationToken = default) =>
            ((IChunkLookup)inner).GetChunksAsync(keys, cancellationToken);

        public Task<long> CountChunksToSetAsync(
            string key, MetadataValue value, IDictionary<string, MetadataValue>? filter, bool overwrite,
            CancellationToken cancellationToken = default) =>
            ((IChunkMetadataWritable)inner).CountChunksToSetAsync(key, value, filter, overwrite, cancellationToken);

        public Task<long> SetChunkMetadataAsync(
            string key, MetadataValue value, IDictionary<string, MetadataValue>? filter, bool overwrite,
            CancellationToken cancellationToken = default) =>
            ((IChunkMetadataWritable)inner).SetChunkMetadataAsync(key, value, filter, overwrite, cancellationToken);
    }

    // The same decorator updated to forward the inner store's completeness answer.
    private sealed class AnsweringDecorator(IVectorStore inner) : ForwardingDecorator(inner), IChunkLookup
    {
        public bool SupportsLookupOfEveryChunk => Inner is IChunkLookup { SupportsLookupOfEveryChunk: true };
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
