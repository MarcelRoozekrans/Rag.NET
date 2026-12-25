using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.DataProviders.Notion.Tests;

public sealed class NotionJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<INotionApi>(NotionJsonContext.Default);
}
