namespace Rag.NET.DependencyInjection;

/// <summary>The decorations one service provider has constructed.</summary>
/// <remarks>
/// Registered by type, never as an instance, so every provider built from a collection creates its
/// own. A record kept on the collection would let one provider's decorators vouch for another
/// provider that never built them (issue #1253).
/// </remarks>
internal sealed class AppliedDecorations
{
    private readonly HashSet<DecorationProbe> _applied = [];
    private readonly Lock _gate = new();

    /// <summary>Records <paramref name="probe"/> as applied.</summary>
    /// <param name="probe">The decoration whose decorator was constructed.</param>
    internal void Add(DecorationProbe probe)
    {
        lock (_gate)
            _applied.Add(probe);
    }

    /// <summary>Whether <paramref name="probe"/> was recorded as applied.</summary>
    /// <param name="probe">The decoration to look up.</param>
    /// <returns><see langword="true"/> when its decorator was constructed by this provider.</returns>
    internal bool Contains(DecorationProbe probe)
    {
        lock (_gate)
            return _applied.Contains(probe);
    }
}
