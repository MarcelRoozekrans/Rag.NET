namespace Rag.NET.Abstractions;

/// <summary>
/// A store whose reads can reach more than its writes do: a federation, which writes to its primary
/// only, and the resilience decorator wrapped around one.
/// </summary>
/// <remarks>
/// Code that reads chunks to write them back must read from the store the write reaches. Through
/// <see cref="IChunkLookup"/> a federation also returns chunks that only a secondary holds, and
/// writing one back would copy it into the primary.
/// </remarks>
internal interface IWriteTargetLookup
{
    /// <summary>
    /// The lookup of the store that writes reach, or <see langword="null"/> when that store cannot
    /// read back every chunk it holds.
    /// </summary>
    IChunkLookup? WriteTargetLookup { get; }

    /// <summary>The lookup of the store that writes to <paramref name="store"/> reach.</summary>
    /// <param name="store">The store written to.</param>
    /// <returns>
    /// The lookup, or <see langword="null"/> when it cannot read back every chunk, or when the store
    /// is a decorator that cannot say where its writes go, over such a store or over another
    /// decorator, which could hide one.
    /// </returns>
    static IChunkLookup? Of(IVectorStore store) =>
        store is IWriteTargetLookup target ? target.WriteTargetLookup
        : store is IVectorStoreDecorator { InnerStoreType: var inner } && HidesTarget(inner) ? null
        : store as IChunkLookup is { SupportsLookupOfEveryChunk: true } lookup ? lookup : null;

    private static bool HidesTarget(Type inner) =>
        typeof(IWriteTargetLookup).IsAssignableFrom(inner) || typeof(IVectorStoreDecorator).IsAssignableFrom(inner);
}
