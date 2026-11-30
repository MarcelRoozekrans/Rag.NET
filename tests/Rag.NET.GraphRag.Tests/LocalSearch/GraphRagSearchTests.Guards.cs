using Rag.NET.Abstractions;
using Rag.NET.Graph;
using Rag.NET.GraphRag.LocalSearch;
using Xunit;

namespace Rag.NET.GraphRag.Tests.LocalSearch;

/// <summary>
/// #1111: graph context reaches the answer prompt only through the caller's retrieval guards.
/// </summary>
/// <remarks>
/// The standard fixture's ÅNGSTRÖM comes from chunk <c>article1_0</c> and KELVIN from
/// <c>article1_1</c>; their relationship comes from <c>article1_0</c>, and one community holds both.
/// A guard denying the Kelvin chunk therefore has to remove KELVIN, his source text and the
/// community, and leave ÅNGSTRÖM and the relationship alone.
/// </remarks>
public sealed partial class GraphRagSearchTests
{
    private static bool IsKelvinChunk(Rag.NET.Models.TextChunk chunk) =>
        chunk.Text.StartsWith("Kelvin", StringComparison.Ordinal);

    [Fact]
    public async Task AnEntityWhoseSourceTheGuardDeniesNeverReachesTheContext()
    {
        await using var fixture = await Fixture.CreateAsync(guards: [new DroppingGuard(IsKelvinChunk)]);

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy physicist", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("KELVIN", EntityRows(context.Text), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("British physicist", context.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("absolute temperature", context.Text, StringComparison.Ordinal);

        // The permitted entity, its own source and the relationship from its own chunk stay.
        Assert.Contains("Swedish physicist", context.Text, StringComparison.Ordinal);
        Assert.Contains("solar spectrum", context.Text, StringComparison.Ordinal);
        Assert.Contains("corresponded with", context.Text, StringComparison.Ordinal);
    }

    /// <remarks>
    /// A community report is written from every member's description, so one denied member hides
    /// the whole report: the operator's most-restrictive rule until #1108 splits graph data per source.
    /// </remarks>
    [Fact]
    public async Task ACommunityWithADeniedMemberNeverReachesTheContext()
    {
        await using var fixture = await Fixture.CreateAsync(guards: [new DroppingGuard(IsKelvinChunk)]);

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy", TestContext.Current.CancellationToken);

        Assert.Equal(0, context.Reports.Rendered);
        Assert.DoesNotContain("Nineteenth-century spectroscopy", context.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeniedGraphTextNeverReachesTheAnswerPrompt()
    {
        await using var fixture = await Fixture.CreateAsync(guards: [new DroppingGuard(IsKelvinChunk)]);

        await fixture.Search.LocalSearchAsync("spectroscopy physicist", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("British physicist", fixture.Model.LastSystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("absolute temperature", fixture.Model.LastSystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Nineteenth-century", fixture.Model.LastSystemPrompt, StringComparison.Ordinal);
    }

    /// <remarks>
    /// A guard that redacts rather than drops, such as the regex guard, has to reach graph text and
    /// source chunks alike: the redacted copy is what the prompt holds.
    /// </remarks>
    [Fact]
    public async Task AGuardsRedactionReachesSourceChunksAndGraphText()
    {
        await using var fixture = await Fixture.CreateAsync(
            guards: [new RedactingGuard("1868"), new RedactingGuard("spectroscopist"), new RedactingGuard("Nineteenth")]);

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("1868", context.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("spectroscopist", context.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Nineteenth", context.Text, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", context.Text, StringComparison.Ordinal);
        Assert.Contains("solar spectrum", context.Text, StringComparison.Ordinal);
    }

    /// <remarks>
    /// Without a keyed read nothing can be checked against the guards, so nothing graph-derived goes
    /// in: the operator chose fail closed over a warning that restricted text was let through.
    /// </remarks>
    [Fact]
    public async Task WithAGuardAndNoKeyedReadNoGraphTextReachesTheContext()
    {
        await using var fixture = await Fixture.CreateAsync(
            documentStore: new NoLookupStore(),
            guards: [new DroppingGuard(_ => false)]);

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy", TestContext.Current.CancellationToken);

        Assert.Equal(0, context.Entities.Rendered);
        Assert.Equal(0, context.Relationships.Rendered);
        Assert.Equal(0, context.Reports.Rendered);
        Assert.DoesNotContain("Swedish physicist", context.Text, StringComparison.Ordinal);
    }

    /// <remarks>
    /// No guard means nothing to enforce, so a store without a keyed read keeps the behaviour it
    /// had: everything but the Sources section.
    /// </remarks>
    [Fact]
    public async Task AnEmptyGuardListChangesNothing()
    {
        await using var fixture = await Fixture.CreateAsync(documentStore: new NoLookupStore(), guards: []);

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy", TestContext.Current.CancellationToken);

        Assert.True(context.Entities.Rendered > 0, "Entities should still be assembled.");
        Assert.True(context.Reports.Rendered > 0, "The report should still be assembled.");
    }

    /// <remarks>
    /// A member with no recorded source chunk cannot be checked, so the community it belongs to is
    /// hidden even though every guard would have passed it.
    /// </remarks>
    [Fact]
    public async Task ACommunityWithAnUncheckableMemberIsHidden()
    {
        await using var fixture = await Fixture.CreateAsync(
            guards: [new DroppingGuard(_ => false)],
            seedExtra: async (graph, ct) =>
            {
                await graph.AddEntitiesAsync([new GraphEntity("BUNSEN", "Person", "German chemist")], ct);
                await graph.SetCommunitiesAsync(
                    [new Community(1, 0, ["ÅNGSTRÖM", "KELVIN", "BUNSEN"], "Nineteenth-century spectroscopy")], ct);
            });

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy", TestContext.Current.CancellationToken);

        Assert.Equal(0, context.Reports.Rendered);
        Assert.True(context.Entities.Rendered > 0, "The checkable entities should still be assembled.");
    }

    /// <remarks>
    /// Relationships written before they recorded their own source chunks are checked through both
    /// endpoints instead: the chunk a relationship came from mentions both, so it is among each
    /// endpoint's sources.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARelationshipWithoutSourcesIsCheckedThroughItsEndpoints(bool denyKelvin)
    {
        await using var fixture = await Fixture.CreateAsync(
            guards: [new DroppingGuard(chunk => denyKelvin && IsKelvinChunk(chunk))],
            seedExtra: (graph, ct) =>
                graph.AddRelationshipsAsync([new GraphRelationship("KELVIN", "ÅNGSTRÖM", "visited the laboratory of")], ct));

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy physicist", TestContext.Current.CancellationToken);

        Assert.Equal(
            !denyKelvin,
            context.Text.Contains("visited the laboratory of", StringComparison.Ordinal));
    }

    /// <remarks>
    /// A community report is written from the relationships between members too, so a relationship
    /// between two members whose own source cannot be checked hides the report.
    /// </remarks>
    [Fact]
    public async Task ACommunityWithAnUncheckableInternalRelationshipIsHidden()
    {
        await using var fixture = await Fixture.CreateAsync(
            guards: [new DroppingGuard(_ => false)],
            seedExtra: (graph, ct) => graph.AddRelationshipsAsync(
                [new GraphRelationship("KELVIN", "ÅNGSTRÖM", "rivalled") { SourceChunkIds = ["missing_0"] }], ct));

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy", TestContext.Current.CancellationToken);

        Assert.Equal(0, context.Reports.Rendered);
        Assert.True(context.Entities.Rendered > 0, "The checkable entities should still be assembled.");
    }

    /// <remarks>
    /// A positional <see langword="null"/> logger bound to the overload without guards before the
    /// guard overload existed, and must still: the call compiling is the assertion.
    /// </remarks>
    [Fact]
    public async Task APositionalNullLoggerStillBindsToTheOverloadWithoutGuards()
    {
        await using var graph = new SqliteGraphStore(":memory:");
        using var vectors = new Rag.NET.Storage.InMemoryVectorStore();

        var search = new GraphRagSearch(
            graph, new GraphChunkStore(vectors), vectors, new StubEmbedder(), new StubChatClient(),
            new LocalSearchContextOptions(), null);

        Assert.Empty(search.Guards);
    }

    /// <remarks>
    /// Text merged into an entity without sources, as a mind-map node written outside ingestion
    /// is, cannot be judged by the entity's other sources, so the entity is left out.
    /// </remarks>
    [Fact]
    public async Task AnEntityHoldingUnsourcedTextIsHidden()
    {
        await using var fixture = await Fixture.CreateAsync(
            guards: [new DroppingGuard(_ => false)],
            seedExtra: (graph, ct) => graph.AddEntitiesAsync(
                [new GraphEntity("KELVIN", "mind_map_node", "Unsourced summary")], ct));

        var context = await fixture.Search.BuildLocalContextAsync(
            "spectroscopy physicist", TestContext.Current.CancellationToken);

        Assert.DoesNotContain("KELVIN", EntityRows(context.Text), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Unsourced summary", context.Text, StringComparison.Ordinal);
        Assert.Contains("Swedish physicist", context.Text, StringComparison.Ordinal);
    }
}
