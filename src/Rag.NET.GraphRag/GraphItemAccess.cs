namespace Rag.NET.GraphRag;

/// <summary>What the retrieval guards decided about one graph item.</summary>
internal enum GraphItemAccess
{
    /// <summary>Every source chunk was read and survived the guards.</summary>
    Permitted,

    /// <summary>Every source chunk was read, and a guard dropped at least one.</summary>
    Denied,

    /// <summary>The item has no sources, or one of them could not be read, so nothing was decided.</summary>
    Uncheckable,
}
