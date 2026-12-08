namespace Rag.NET.Qdrant;

/// <summary>What <see cref="QdrantVectorStore.MigratePointIdsAsync"/> changed.</summary>
/// <param name="Moved">Points moved from a random id to the id derived from their chunk key.</param>
/// <param name="DuplicatesRemoved">
/// Random-id points deleted without a move, because their chunk key already had its derived point:
/// a copy stored again after the upgrade, or a second copy stored by an earlier version.
/// </param>
public sealed record QdrantPointIdMigrationResult(long Moved, long DuplicatesRemoved);
