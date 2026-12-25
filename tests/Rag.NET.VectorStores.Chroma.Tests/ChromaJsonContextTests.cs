using Rag.NET.Chroma;
using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.VectorStores.Chroma.Tests;

public sealed class ChromaJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<IChromaApi>(ChromaJsonContext.Default);
}
