using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Xunit;

namespace Rag.NET.Tests.Pipeline;

/// <summary>A run says how far it is, and a cancelled one is picked up where it stopped (#1104).</summary>
public partial class ReindexStaleTests
{
    [Fact]
    public async Task ARun_ReportsEachStaleDocumentAsItStarts_AndTheEnd()
    {
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = ("legacy-model", 3);
        versions.Rows["doc-current"] = (CurrentModel, 3);
        versions.Rows["doc-2"] = ("legacy-model", 3);
        versions.Rows["doc-gone"] = ("legacy-model", 3);
        var progress = new RecordedProgress();

        var result = await RunAsync(
            versions, MakeDataManager(("doc-1", ["a"]), ("doc-2", ["b"]), ("doc-gone", [])), new(), progress,
            TestContext.Current.CancellationToken);

        Assert.Equal(["doc-1", "doc-2"], result.Reindexed);
        Assert.Equal("doc-gone", Assert.Single(result.Failed).DocumentId);
        Assert.Equal(["0/3 doc-1", "1/3 doc-2", "2/3 doc-gone", "3/3 "], progress.Lines);
    }

    [Fact]
    public async Task ARunThatIncludesUnstampedDocuments_CountsEveryDocumentItLooksAt()
    {
        var versions = new FakeVersionStore();
        versions.Rows["doc-current"] = (CurrentModel, 3);
        versions.Rows["doc-stale"] = ("legacy-model", 3);
        var manager = WithDocuments(
            MakeDataManager(("doc-current", ["a"]), ("doc-stale", ["b"]), ("doc-unstamped", ["c"])),
            "doc-current", "doc-stale", "doc-unstamped");
        var progress = new RecordedProgress();

        var result = await RunAsync(
            versions, manager, new EmbeddingVersioningOptions { IncludeUnstamped = true }, progress,
            TestContext.Current.CancellationToken);

        Assert.Contains("doc-unstamped", result.Reindexed, StringComparer.Ordinal);
        Assert.Equal(["0/3 doc-current", "1/3 doc-stale", "2/3 doc-unstamped", "3/3 "], progress.Lines);
    }

    [Fact]
    public async Task ARunWithNothingToDo_ReportsOnlyTheEnd()
    {
        var versions = new FakeVersionStore();
        versions.Rows["doc-current"] = (CurrentModel, 3);
        var nothingStale = new RecordedProgress();
        var reportOnly = new RecordedProgress();

        _ = await RunAsync(versions, MakeDataManager(), new(), nothingStale, TestContext.Current.CancellationToken);
        versions.Rows["doc-stale"] = ("legacy-model", 3);
        var result = await RunAsync(versions, manager: null, new(), reportOnly, TestContext.Current.CancellationToken);

        Assert.Equal(["0/0 "], nothingStale.Lines);
        Assert.Equal(["doc-stale"], result.ReportedStale);
        Assert.Equal(["0/0 "], reportOnly.Lines);
    }

    [Fact]
    public async Task ACancelledRun_LeavesTheRest_AndTheNextRunEmbedsOnlyThat()
    {
        var versions = new FakeVersionStore();
        versions.Rows["doc-1"] = ("legacy-model", 3);
        versions.Rows["doc-2"] = ("legacy-model", 3);
        versions.Rows["doc-3"] = ("legacy-model", 3);
        var manager = MakeDataManager(("doc-1", ["one"]), ("doc-2", ["two"]), ("doc-3", ["three"]));
        using var cancel = new CancellationTokenSource();
        var stopAtSecond = new RecordedProgress(p =>
        {
            if (p.Done == 1)
                cancel.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(versions, manager, new(), stopAtSecond, cancel.Token));

        Assert.Equal((CurrentModel, 3), versions.Rows["doc-1"]);
        Assert.Equal(("legacy-model", 3), versions.Rows["doc-2"]);

        var embedder = CurrentEmbedder();
        var progress = new RecordedProgress();
        var result = await RunAsync(versions, manager, new(), progress, TestContext.Current.CancellationToken, embedder);

        Assert.Equal(["doc-2", "doc-3"], result.Reindexed);
        var embedded = embedder.Calls.SelectMany(texts => texts).ToList();
        Assert.Contains("two", embedded, StringComparer.Ordinal);
        Assert.Contains("three", embedded, StringComparer.Ordinal);
        Assert.DoesNotContain("one", embedded, StringComparer.Ordinal);
        Assert.Equal(["0/2 doc-2", "1/2 doc-3", "2/2 "], progress.Lines);
    }

    /// <remarks>A data manager need not look at the token itself while it lists.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunCancelledWhileTheDocumentsAreListed_DoesNotReportAResult(bool includeUnstamped)
    {
        using var cancel = new CancellationTokenSource();
        var manager = WithDocuments(MakeDataManager(("doc-unstamped", ["a"])), "doc-unstamped");
        manager.When(m => m.GetDocumentsAsync(Arg.Any<CancellationToken>())).Do(_ => cancel.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(
            new FakeVersionStore(), manager, new EmbeddingVersioningOptions { IncludeUnstamped = includeUnstamped },
            new RecordedProgress(), cancel.Token));
    }

    [Fact]
    public async Task ARunCancelledWhileItReadsTheList_DoesNotReportAResult()
    {
        using var cancel = new CancellationTokenSource();
        var manager = MakeDataManager();
        manager.GetDocumentsAsync(Arg.Any<CancellationToken>()).Returns(new CancellingList(cancel));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(
            new FakeVersionStore(), manager, new(), new RecordedProgress(), cancel.Token));
    }

    /// <summary>Cancels the run when its documents are read.</summary>
    private sealed class CancellingList(CancellationTokenSource cancel) : IReadOnlyList<DocumentSummary>
    {
        public int Count => 1;

        public DocumentSummary this[int index] => new()
        {
            DocumentId = new DocumentId("doc-unstamped"), FileName = "a.txt", ChunkCount = 1, IngestedAt = DateTimeOffset.UnixEpoch,
        };

        public IEnumerator<DocumentSummary> GetEnumerator()
        {
            cancel.Cancel();
            yield return this[0];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static Task<ReindexResult> RunAsync(
        IEmbeddingVersionStore versions, IRagDataManager? manager, EmbeddingVersioningOptions options,
        IProgress<ReindexProgress> progress, CancellationToken ct, FakeEmbedder? embedder = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(versions);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embedder ?? CurrentEmbedder());
        services.AddSingleton<IVectorStore>(new RecordingVectorStore());
        services.AddSingleton(options);
        if (manager is not null)
            services.AddSingleton(manager);
        return Pipeline().ReindexStaleAsync(services.BuildServiceProvider(), ingestionOptions: null, progress, ct);
    }

    /// <summary>Keeps reports in order, which <see cref="Progress{T}"/> does not promise.</summary>
    private sealed class RecordedProgress(Action<ReindexProgress>? onReport = null) : IProgress<ReindexProgress>
    {
        public List<string> Lines { get; } = [];

        public void Report(ReindexProgress value)
        {
            Lines.Add($"{value.Done}/{value.Total} {value.DocumentId}");
            onReport?.Invoke(value);
        }
    }
}
