using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.DataProviders.Asana.Tests;

public sealed class AsanaJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<IAsanaApi>(AsanaJsonContext.Default);
}
