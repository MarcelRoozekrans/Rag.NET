using Qdrant.Client.Grpc;
using Rag.NET.Qdrant;
using Xunit;

namespace Rag.NET.VectorStores.Qdrant.Tests;

/// <summary>
/// Docker-free coverage of how <see cref="QdrantVectorStore.MigratePointIdsAsync"/> turns a read
/// point's vectors into an upsert's input, for the shapes a store-written collection never holds.
/// Constructing the store never contacts a server.
/// </summary>
public class QdrantPointMoveConversionTests
{
    [Fact]
    public void APointReadWithoutVectorsCannotBeMovedAndTheErrorNamesIt()
    {
        using var store = new QdrantVectorStore("localhost", 6334, "no-vectors", 3);
        var point = new RetrievedPoint { Id = new PointId { Num = 42 } };

        var error = Assert.Throws<InvalidOperationException>(() => store.ToVectors(point));

        Assert.Contains("42", error.Message, StringComparison.Ordinal);
        Assert.Contains("'no-vectors'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMultiDenseVectorStaysMultiDense()
    {
        var multi = new MultiDenseVector
        {
            Vectors = { new DenseVector { Data = { 1f, 2f } }, new DenseVector { Data = { 3f, 4f } } },
        };

        var vector = QdrantVectorStore.ToVector(new VectorOutput { MultiDense = multi });

        Assert.Equal(Vector.VectorOneofCase.MultiDense, vector.VectorCase);
        Assert.Equal(multi, vector.MultiDense);
    }
}
