using Rag.NET.Raptor.Store;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// A leaf store that can hold one <see cref="GetAllLeavesAsync"/> call, before or after it reads the
/// leaves. The behaviour reads under its snapshot gate, so no other build can take a stamp while
/// a read is held; to run another build meanwhile, hold the summary instead.
/// </summary>
internal sealed class GatedLeafStore(IRaptorLeafStore inner) : IRaptorLeafStore
{
    private Gate? _gate;

    /// <summary>Holds the next leaf read until the returned release completes.</summary>
    /// <param name="beforeRead">Hold before reading the leaves instead of after.</param>
    /// <returns>Completes when the read is held, and the release that lets it go on.</returns>
    public (Task Reached, TaskCompletionSource Release) HoldNextRead(bool beforeRead = false)
    {
        var gate = new Gate { BeforeRead = beforeRead };
        _gate = gate;
        return (gate.Reached.Task, gate.Release);
    }

    public async Task<IReadOnlyList<RaptorLeaf>> GetAllLeavesAsync(CancellationToken cancellationToken = default)
    {
        var gate = Interlocked.Exchange(ref _gate, null);
        if (gate is { BeforeRead: true })
        {
            gate.Reached.SetResult();
            await gate.Release.Task;
        }

        var leaves = await inner.GetAllLeavesAsync(cancellationToken);
        if (gate is { BeforeRead: false })
        {
            gate.Reached.SetResult();
            await gate.Release.Task;
        }

        return leaves;
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);

    public Task AddLeavesAsync(IReadOnlyList<RaptorLeaf> leaves, CancellationToken cancellationToken = default) =>
        inner.AddLeavesAsync(leaves, cancellationToken);

    public Task<int> CountAsync(CancellationToken cancellationToken = default) => inner.CountAsync(cancellationToken);

    public Task RemoveDocumentAsync(string documentId, CancellationToken cancellationToken = default) =>
        inner.RemoveDocumentAsync(documentId, cancellationToken);

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private sealed class Gate
    {
        public bool BeforeRead { get; init; }

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
