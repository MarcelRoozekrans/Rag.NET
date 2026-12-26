using System.Diagnostics;
using Xunit;

namespace Rag.NET.Testing;

/// <summary>
/// What every vector store package has to emit for one search: the <c>retrieval</c> span of the
/// GenAI conventions, inside the store's own span, naming the same collection (#1072).
/// </summary>
internal static class RetrievalSpanAssert
{
    /// <summary>Asserts it for the one search among <paramref name="spans"/>.</summary>
    /// <param name="spans">The spans of the test.</param>
    public static void InsideTheSearchSpan(IReadOnlyCollection<Activity> spans)
    {
        var search = Assert.Single(
            spans, a => string.Equals(a.OperationName, "ragnet.vectorstore.search", StringComparison.Ordinal));
        var collection = search.GetTagItem("ragnet.vectorstore.collection");
        Assert.NotNull(collection);
        Assert.Equal(collection, search.GetTagItem("vectorstore.collection"));

        var retrieval = Assert.Single(
            spans, a => a.OperationName.StartsWith("retrieval", StringComparison.Ordinal));
        Assert.Equal($"retrieval {collection}", retrieval.DisplayName);
        Assert.Equal("retrieval", retrieval.GetTagItem("gen_ai.operation.name"));
        Assert.Equal(collection, retrieval.GetTagItem("gen_ai.data_source.id"));
        Assert.Equal(search.SpanId, retrieval.ParentSpanId);
    }
}
