namespace Rag.NET.Abstractions;

/// <summary>
/// A store that is not <see cref="ISparseSearchable"/> itself but writes to one that is, such as a
/// federation whose primary is sparse-capable.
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
