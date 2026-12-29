using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Retrieval;

/// <summary>
/// Time weighting by rank, as it applies to one call (#1105): the decay, how strongly it counts, and
/// where the dates are. Everything here decides the order, so all of it is in the result cache's key.
/// </summary>
/// <param name="DecayRate">λ in <c>e^(−λ × age_hours)</c>.</param>
/// <param name="RankK">The constant in <c>decay / (RankK + rank)</c>.</param>
/// <param name="FallbackMetadataKeys">Where to look for a date after the reserved keys.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct RankTimeWeighting(double DecayRate, int RankK, IReadOnlyList<string> FallbackMetadataKeys)
{
    private static readonly TimeWeightedOptions s_unregistered = new();

    /// <summary>
    /// What applies to a call, or <see langword="null"/> when it is not weighted by rank. The one place
    /// that decides it: <see cref="Behaviors.TimeWeightingBehavior"/>, the result cache's key and
    /// <see cref="TimeWeightedRetriever"/>, which stands aside, have to agree.
    /// </summary>
    /// <param name="options">The call's options.</param>
    /// <param name="registered">What <c>UseTimeWeighting</c> registered, if anything.</param>
    internal static RankTimeWeighting? For(RetrievalOptions options, TimeWeightedOptions? registered)
    {
        if (!options.UseTimeWeighting)
            return null;

        if (options.TimeWeightingHalfLife is null && registered?.Mode != TimeWeightingMode.Rank)
            return null;

        var settings = registered ?? s_unregistered;
        var rate = options.TimeWeightingHalfLife is { } halfLife ? RateOf(halfLife) : RateOf(settings);
        return new RankTimeWeighting(rate, settings.RankK, settings.FallbackMetadataKeys);
    }

    /// <summary>The registered decay per hour: <see cref="TimeWeightedOptions.HalfLife"/> when set, else the rate.</summary>
    /// <param name="options">The registered options.</param>
    internal static double RateOf(TimeWeightedOptions options) =>
        options.HalfLife is { } halfLife ? RateOf(halfLife) : options.DecayRate;

    private static double RateOf(TimeSpan halfLife) => Math.Log(2) / halfLife.TotalHours;

    /// <summary>
    /// Orders <paramref name="results"/>, best first on arrival, by <c>decay / (RankK + rank)</c>, and
    /// returns the first <paramref name="topK"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ages count from the newest dated result, not from <paramref name="now"/>. The decay is exponential, so
    /// the order is the same, and it does not go out of date in a cache. A date in the future counts as
    /// <paramref name="now"/>, so a pool that holds one does depend on the time of the query.
    /// </para>
    /// <para>
    /// A result without a date gets the mean decay of the dated ones, so that a missing date neither helps
    /// nor harms it. Without any date the order does not change.
    /// </para>
    /// <para>
    /// The weights are compared as logarithms. As plain numbers, two results that are both old enough would
    /// both be zero, and the newer one would not come first.
    /// </para>
    /// </remarks>
    /// <param name="results">The pool, best first.</param>
    /// <param name="topK">How many to return.</param>
    /// <param name="now">The time of the query, in UTC.</param>
    /// <param name="logger">Told about a date that does not parse.</param>
    internal IReadOnlyList<SearchResult> Apply(
        IReadOnlyList<SearchResult> results, int topK, DateTime now, ILogger logger)
    {
        var dates = new DateTime?[results.Count];
        DateTime? newest = null;
        for (var i = 0; i < dates.Length; i++)
        {
            if (TimeWeightedRetriever.ResolveTimestamp(results[i].Chunk, FallbackMetadataKeys, logger) is not { } date)
                continue;

            dates[i] = date > now ? now : date;
            if (newest is null || dates[i] > newest)
                newest = dates[i];
        }

        if (newest is not { } reference)
            return results.Count <= topK ? results : [.. results.Take(topK)];

        var rate = DecayRate;
        var rankK = (double)RankK;
        var logDecays = Array.ConvertAll(dates, date => date is { } d ? -rate * (reference - d).TotalHours : (double?)null);

        // At least one term is 1, the newest, so the mean is above zero and its logarithm finite.
        var undated = Math.Log(logDecays.OfType<double>().Average(Math.Exp));

        // The sort is stable: equal weights keep the order they arrived in.
        return
        [
            .. results
                .Select((result, i) => (Result: result, Weight: (logDecays[i] ?? undated) - Math.Log(rankK + i + 1)))
                .OrderByDescending(weighted => weighted.Weight)
                .Take(topK)
                .Select(weighted => weighted.Result),
        ];
    }
}
