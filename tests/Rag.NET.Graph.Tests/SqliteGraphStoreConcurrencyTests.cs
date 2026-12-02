using Xunit;

namespace Rag.NET.Graph.Tests;

/// <summary>#1113: the store is a singleton, so overlapping calls must not share a transaction.</summary>
public class SqliteGraphStoreConcurrencyTests : IAsyncDisposable
{
    private const int Workers = 16;
    private const int Rounds = 40;

    private readonly SqliteGraphStore _store = new(":memory:");

    [Fact]
    public async Task OverlappingWrites_AllLand_WithoutTransactionErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var start = new Barrier(Workers);

        var tasks = Enumerable.Range(0, Workers).Select(worker => Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait(ct);
                for (var round = 0; round < Rounds; round++)
                {
                    var name = $"E{worker}-{round}";
                    _store.AddEntitiesAsync([new GraphEntity(name, "Org", "d")], ct).GetAwaiter().GetResult();
                    _store.AddRelationshipsAsync([new GraphRelationship(name, "Hub", "r")], ct).GetAwaiter().GetResult();
                }
            },
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        await Task.WhenAll(tasks);

        var snapshot = await _store.GetFullGraphAsync(ct);
        Assert.Equal(Workers * Rounds, snapshot.Entities.Count(e => e.Name.StartsWith('E')));
        Assert.Equal(Workers * Rounds, snapshot.Relationships.Count);
    }

    [Fact]
    public async Task OverlappingReadsAndWrites_DoNotFail()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.AddEntitiesAsync([new GraphEntity("Hub", "Org", "d")], ct);
        using var start = new Barrier(Workers);

        var tasks = Enumerable.Range(0, Workers).Select(worker => Task.Factory.StartNew(
            () =>
            {
                start.SignalAndWait(ct);
                for (var round = 0; round < Rounds; round++)
                {
                    if (worker % 2 == 0)
                    {
                        _store.AddEntitiesAsync([new GraphEntity($"W{worker}-{round}", "Org", "d")], ct)
                            .GetAwaiter().GetResult();
                    }
                    else
                    {
                        _store.GetFullGraphAsync(ct).GetAwaiter().GetResult();
                        _store.GetNeighborsAsync("Hub", 1, ct).GetAwaiter().GetResult();
                    }
                }
            },
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ToArray();

        await Task.WhenAll(tasks);
    }

    public ValueTask DisposeAsync() => _store.DisposeAsync();
}
