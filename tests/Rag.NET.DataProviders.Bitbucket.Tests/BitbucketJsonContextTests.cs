using Rag.NET.Testing;
using Xunit;

namespace Rag.NET.DataProviders.Bitbucket.Tests;

public sealed class BitbucketJsonContextTests
{
    [Fact]
    public void Context_CoversEveryApiType_AndReadsSparsePayloadsLikeReflection() =>
        JsonContextParity.AssertMatchesReflection<IBitbucketApi>(BitbucketJsonContext.Default);
}
