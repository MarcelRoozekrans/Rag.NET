using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.DataProviders.Zendesk.Tests;

public sealed class ZendeskJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<IZendeskApi>(ZendeskJsonContext.Default);
}
