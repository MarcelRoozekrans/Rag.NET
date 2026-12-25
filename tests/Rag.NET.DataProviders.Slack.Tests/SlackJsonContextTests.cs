using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.DataProviders.Slack.Tests;

public sealed class SlackJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<ISlackApi>(SlackJsonContext.Default);
}
