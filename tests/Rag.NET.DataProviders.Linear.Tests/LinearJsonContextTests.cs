using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.DataProviders.Linear.Tests;

public sealed class LinearJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<ILinearApi>(LinearJsonContext.Default);
}
