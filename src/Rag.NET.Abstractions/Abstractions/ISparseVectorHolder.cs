namespace Rag.NET.Abstractions;

/// <summary>
/// A store that is not <see cref="ISparseSearchable"/> itself but may write to one that is: a
/// federation, whose primary may be sparse-capable, and the resilience decorator wrapped around one.
/// </summary>
/// <remarks>
/// <see cref="DocumentReplacement"/> deletes first on a store that can hold sparse vectors: a dense
/// write does not replace them on every store, so writing first would leave a previous version's
/// sparse vectors on the rewritten indices (#1215). A store that only forwards its writes is not
/// <see cref="ISparseSearchable"/>, so it says so here instead.
/// </remarks>
internal interface ISparseVectorHolder
{
    /// <summary>Whether the store its writes reach can hold sparse vectors.</summary>
    bool HoldsSparseVectors { get; }
}
