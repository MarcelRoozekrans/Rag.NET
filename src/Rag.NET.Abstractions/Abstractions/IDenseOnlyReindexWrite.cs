namespace Rag.NET.Abstractions;

/// <summary>
/// A write whose <see cref="IReindexWrite.DocumentChunks"/> get no sparse vectors, because nothing
/// searches them by one. GraphRAG's chunks in a shared store are such (#1229).
/// </summary>
internal interface IDenseOnlyReindexWrite : IReindexWrite;
