using Rag.NET.Models.Options;

namespace Rag.NET.Abstractions;

/// <summary>
/// A search cannot be limited to one embedding model, because of how the host or its store is
/// configured (#1104). See <see cref="EmbeddingVersioningOptions.SearchActiveModelOnly"/>.
/// </summary>
/// <remarks>
/// Public contracts name its base type. It is a type of its own so that a step which skips a failed
/// search, as multi-query does, does not report a wrong configuration as "nothing found".
/// </remarks>
/// <param name="message">What is wrong, and how to correct it.</param>
internal sealed class ActiveModelFilterException(string message) : InvalidOperationException(message);
