using Rag.NET.Raptor.Store;

namespace Rag.NET.Raptor.Tests;

/// <summary>
/// A leaf store that can hold one <see cref="GetAllLeavesAsync"/> call after it has read the
/// leaves, so a test can run another build while that one sits between its stamp and its write.
/// </summary>
internal sealed class GatedLeafStore(IRaptorLeafStore inner) : IRaptorLeafStore
{
    private Gate? _gate;

    /// <summary>Holds the next leaf read until the returned release completes.</summary>
    /// <returns>Completes when the held read has its leaves, and the release that lets it return.</returns>
    public (Task Reached, TaskCompletionSource Release) HoldNextRead()
    {
        var gate = new Gate();
        _gate = gate;
        return (gate.Reached.Task, gate.Release);
    }

    public async Task<IReadOnlyList<RaptorLeaf>> GetAllLeavesAsync(CancellationToken cancellationToken = default)
    {
        var leaves = await inner.GetAllLeavesAsync(cancellationToken);
        if (Interlocked.Exchange(ref _gate, null) is { } gate)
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
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
