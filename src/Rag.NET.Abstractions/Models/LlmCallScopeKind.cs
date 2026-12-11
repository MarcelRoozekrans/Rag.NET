namespace Rag.NET.Models;

/// <summary>What kind of operation an <see cref="LlmCallScope"/> covers.</summary>
public enum LlmCallScopeKind
{
    /// <summary>One retrieval: query transformation, HyDE, multi-query, self-query and the rest.</summary>
    Query = 0,

    /// <summary>One document's ingestion.</summary>
    Document = 1,

    /// <summary>Answer generation after retrieval. Never capped.</summary>
    Answer = 2,

    /// <summary>Any other Rag.NET operation that calls a chat model, such as a rebuild. Never capped.</summary>
    Uncapped = 3,
}
