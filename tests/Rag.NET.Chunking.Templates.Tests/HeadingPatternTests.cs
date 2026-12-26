using System.Text.RegularExpressions;
using Xunit;

namespace Rag.NET.Chunking.Templates.Tests;

public sealed class HeadingPatternTests
{
    [Fact]
    public void DefaultPatterns_HaveNoTimeLimit()
    {
        string[] defaults =
        [
            .. new BookChunkingOptions().HeadingPatterns,
            .. new LegalChunkingOptions().HeadingPatterns,
        ];

        Assert.All(defaults, pattern =>
            Assert.Equal(Regex.InfiniteMatchTimeout, HeadingPattern.Compile(pattern).MatchTimeout));
    }

    [Theory]
    [InlineData("^Chapter ")]
    [InlineData("^(?=CHAPTER)")]
    [InlineData(@"^(\w)\1")]
    public void ConfiguredPattern_KeepsALimit(string pattern) =>
        Assert.Equal(TimeSpan.FromSeconds(1), HeadingPattern.Compile(pattern).MatchTimeout);
}
