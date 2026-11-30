using System.Runtime.CompilerServices;
using Rag.NET.Graph;

namespace Rag.NET.GraphRag;

/// <summary>
/// Orders the writes to one graph store that community reports depend on: document removal, and
/// committing and publishing a detection run's reports (#1112).
/// </summary>
/// <remarks>
/// <para>
/// Report generation takes minutes of model calls and holds no lock. Only the commit holds this
/// gate, together with the check that the run's snapshot is still current, so a removal cannot
/// slip between the check and the write. GraphRAG's own removals take the gate too; a removal made
/// by calling <see cref="IGraphStore.RemoveDocumentAsync"/> directly does not, but the snapshot
/// check still catches it unless it lands inside the commit itself.
/// </para>
/// <para>
/// <b>Tickets order publication.</b> Each run takes a ticket when it starts. A run whose ticket is
/// older than the last one published is discarded, so an earlier run finishing late cannot replace
/// a newer report set with its own.
/// </para>
/// <para>One gate per graph store instance, kept for as long as the store is alive.</para>
/// </remarks>
internal sealed class GraphStoreGate
{
    private static readonly ConditionalWeakTable<IGraphStore, GraphStoreGate> s_gates = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _issued;
    private long _published;

    /// <summary>The gate of a store.</summary>
    /// <param name="graphStore">The store.</param>
    /// <returns>Its gate, created on first use.</returns>
    internal static GraphStoreGate For(IGraphStore graphStore) => s_gates.GetValue(graphStore, static _ => new());

    /// <summary>Removes a document from a store while no report commit runs.</summary>
    /// <param name="graphStore">The store.</param>
    /// <param name="documentId">The document.</param>
    /// <param name="ct">Cancels the wait and the removal.</param>
    internal static async Task RemoveDocumentAsync(IGraphStore graphStore, string documentId, CancellationToken ct)
    {
        var gate = For(graphStore);
        await gate._gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _ = await graphStore.RemoveDocumentAsync(documentId, ct).ConfigureAwait(false);
        }
        finally
        {
            gate._gate.Release();
        }
    }

    /// <summary>Takes a ticket for a detection run that is starting.</summary>
    /// <returns>The ticket.</returns>
    internal long Issue() => Interlocked.Increment(ref _issued);

    /// <summary>Runs a commit under the gate, unless a newer run has already published.</summary>
    /// <param name="ticket">The run's ticket.</param>
    /// <param name="commit">Checks the snapshot and writes; returns whether it published.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>Whether the run's reports were published.</returns>
    internal async Task<bool> CommitAsync(long ticket, Func<Task<bool>> commit, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ticket < _published || !await commit().ConfigureAwait(false))
            {
                return false;
            }

            _published = ticket;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
