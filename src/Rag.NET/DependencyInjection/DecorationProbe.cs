using Microsoft.Extensions.DependencyInjection;

namespace Rag.NET.DependencyInjection;

/// <summary>
/// Identifies one claimed decoration. Its decorator factory marks it in the provider that
/// constructed the decorator, so each provider built from a collection keeps its own answer
/// (issue #1253).
/// </summary>
internal sealed class DecorationProbe
{
    /// <summary>Records that the decorator was constructed by <paramref name="serviceProvider"/>.</summary>
    /// <param name="serviceProvider">The provider passed to the decorator's factory.</param>
    internal void MarkApplied(IServiceProvider serviceProvider) =>
        serviceProvider.GetRequiredService<AppliedDecorations>().Add(this);

    /// <summary>Whether the decoration reached the graph <paramref name="serviceProvider"/> resolves.</summary>
    /// <param name="serviceProvider">The provider being validated.</param>
    /// <returns><see langword="true"/> once that provider constructed the decorator.</returns>
    internal bool IsApplied(IServiceProvider serviceProvider) =>
        serviceProvider.GetService<AppliedDecorations>()?.Contains(this) ?? false;
}
