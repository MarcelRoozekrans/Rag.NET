using Rag.NET.Weaviate;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.VectorStores.Weaviate.Tests;

public sealed class WeaviateJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<IWeaviateApi>(WeaviateJsonContext.Default);
}
