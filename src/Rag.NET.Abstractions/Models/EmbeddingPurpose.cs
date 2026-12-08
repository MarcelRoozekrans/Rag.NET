namespace Rag.NET.Models;

/// <summary>
/// What a text is embedded for: matched as a search query, or stored and matched as a document.
/// Asymmetric embedding models encode the two differently. Voyage and Cohere read an
/// <c>input_type</c>, Gemini a <c>task_type</c>, and e5 and bge expect <c>query: </c> and
/// <c>passage: </c> prefixes. Rag.NET names the purpose of every embedding call and passes it to an
/// <see cref="Options.EmbeddingPurposeOptions"/> hook, which turns it into the provider's options.
/// </summary>
public enum EmbeddingPurpose
{
    /// <summary>A search query, matched against stored documents.</summary>
    Query,

    /// <summary>A text that is stored and searched, or compared with other stored texts.</summary>
    Document,
}
