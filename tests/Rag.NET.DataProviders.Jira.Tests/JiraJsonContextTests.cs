using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.DataProviders.Jira.Tests;

public sealed class JiraJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<IJiraApi>(JiraJsonContext.Default);
}
