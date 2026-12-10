namespace Rag.NET.Abstractions;

/// <summary>
/// A store that is not <see cref="ISparseSearchable"/> itself but may write to one that is: a
/// federation, whose primary may be sparse-capable, and the resilience decorator wrapped around one.
/// </summary>
/// <remarks>
/// A dense write does not replace a sparse vector on every store, so <see cref="DocumentReplacement"/>
/// writes a replaced document first on a store that can hold sparse vectors only when it can also
/// clear the rewritten indices' sparse vectors after the write, or when that write already replaces
/// them (#1230); otherwise it deletes first (#1215).
/// A store that only forwards its writes is not <see cref="ISparseSearchable"/>, so it says both
/// here instead, and forwards the clear.
/// </remarks>
internal interface ISparseVectorHolder
{
    /// <summary>Whether the store its writes reach can hold sparse vectors.</summary>
    bool HoldsSparseVectors { get; }

    /// <summary>
    /// Whether a dense write to the store its writes reach replaces the whole chunk, sparse
    /// vector included; see <see cref="ISparseSearchable.DenseWriteReplacesSparseVectors"/>.
    /// </summary>
    bool DenseWriteReplacesSparseVectors { get; }

    /// <summary>
    /// Whether the store its writes reach implements
    /// <see cref="ISparseSearchable.DeleteSparseVectorsAsync(string, int, int, CancellationToken)"/>.
    /// </summary>
    bool SupportsDeleteSparseVectors { get; }

    /// <summary>Clears a range of sparse vectors in the store its writes reach.</summary>
    /// <inheritdoc cref="ISparseSearchable.DeleteSparseVectorsAsync(string, int, int, CancellationToken)"/>
    Task DeleteSparseVectorsAsync(string documentId, int fromChunkIndex, int toChunkIndex, CancellationToken cancellationToken);
}
