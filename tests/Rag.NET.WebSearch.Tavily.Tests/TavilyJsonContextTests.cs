using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.WebSearch.Tavily.Tests;

public sealed class TavilyJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<ITavilyApi>(TavilyJsonContext.Default);
}
