using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.Pipeline;
using Rag.NET.Telemetry;
using ZeroAlloc.Inject;
using ZeroAlloc.Results;

namespace Rag.NET.Retrieval;

/// <summary>
/// Thin facade over the retrieval pipeline.
/// Replaces the nested decorator factory (BuildRetrieverChain).
/// </summary>
[Singleton(As = typeof(IRetriever))]
public sealed class PipelineRetriever : IRetriever
{
    [Inject] public Pipeline<RetrievalContext, IReadOnlyList<SearchResult>> Pipeline { get; set; } = null!;
    [Inject(Required = false)] public ILogger<PipelineRetriever>? Logger { get; set; }

    /// <summary>Registered by <c>UseCallBudgets</c>; a per-call cap without it fails validation (#1106).</summary>
    /// <remarks>
    /// <c>RetrieveAsync</c> joins the query scope <c>RagPipeline</c> or a deep-research parent
    /// opened, else opens one, so a retrieval through <c>IRetriever</c> alone is budgeted too.
    /// </remarks>
    [Inject(Required = false)] public CallBudgetOptions? CallBudgets { get; set; }

    public async Task<Result<IReadOnlyList<SearchResult>, RagError>> RetrieveAsync(
        string query,
        RetrievalOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (options is not null && Validate(options, CallBudgets) is { } invalid)
            return Result<IReadOnlyList<SearchResult>, RagError>.Failure(invalid);
        using var budget = LlmCallScope.BeginQuery(options?.MaxLlmCalls, options?.MaxLlmTokens);

        var resolvedOptions = options ?? new RetrievalOptions();
        var ctx = new RetrievalContext
        {
            Query = query,
            Options = resolvedOptions,
            Logger = (ILogger?)Logger ?? NullLogger.Instance,
        };

        var logger = Logger;
        using var activity = RagTelemetry.ActivitySource.StartActivity("ragnet.retrieve");

        // The hash has exactly two readers — the span tag and the log scope — and by default
        // neither exists: no OpenTelemetry listener leaves `activity` null, and the logger is
        // [Inject(Required = false)]. It used to be an argument to `activity?.SetTag`, where the
        // null-conditional short-circuited it away; hoisting it into a local to share with the
        // scope made it unconditional, and every retrieval has paid for a SHA-256 and four
        // string allocations nothing read since. The two readers have independent lifetimes, so
        // the guard asks about both — and still computes the hash at most once.
        var queryHash = activity is null && logger is null ? null : HashQuery(query);
        activity?.SetTag("query.hash", queryHash);
        activity?.SetTag("top.k", resolvedOptions.TopK);

        using var scope = queryHash is null
            ? null
            : logger?.BeginScope(new Dictionary<string, object>(StringComparer.Ordinal) { ["query_hash"] = queryHash });

        var sw = Stopwatch.StartNew();
        try
        {
            var result = await Pipeline.ExecuteAsync(ctx, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("result.count", result.Count);
            RagTelemetry.ChunksRetrieved.Add(result.Count);
            return Result<IReadOnlyList<SearchResult>, RagError>.Success(result);
        }
        catch (OperationCanceledException) { throw; }
        catch (CallRefusedException ex)
        {
            // A refusal, such as a spent budget, is not a storage failure: nothing was called (#937).
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RagTelemetry.RetrieveErrors.Add(1);
            return Result<IReadOnlyList<SearchResult>, RagError>.Failure(new RagError.CallRefused(ex));
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            RagTelemetry.RetrieveErrors.Add(1);
            return Result<IReadOnlyList<SearchResult>, RagError>.Failure(new RagError.StorageFailed(ex));
        }
        finally
        {
            CallBudgetTelemetry.Tag(activity);
            sw.Stop();
            RagTelemetry.RetrieveDuration.Record(sw.Elapsed.TotalMilliseconds);
        }
    }

    /// <summary>
    /// The generated validator for per-call options, with its nested
    /// <c>EnsembleOptionsValidator</c>; both are stateless, so one instance serves every call.
    /// This replaced a hand-written check block that early-returned on the first failure — the
    /// generated validator reports every failure at once, and covers the properties the manual
    /// block never remembered to (the candidate counts and <c>MinScore</c>, issue #94).
    /// </summary>
    private static readonly RetrievalOptionsValidator OptionsValidator =
        new RetrievalOptionsValidator(new EnsembleOptionsValidator());

    /// <summary>
    /// Rejects per-call options that violate the constraints declared on
    /// <see cref="RetrievalOptions"/> and <see cref="EnsembleOptions"/>, so a bad value fails
    /// loudly here instead of silently skewing a pipeline stage. Failures are mapped into
    /// <see cref="Models.ValidationFailure"/> the same way <c>PipelineIngestor.MapFailures</c>
    /// does: the span hoisted into a local, then an indexed loop into an array —
    /// <c>ValidationFailure</c> is a non-readonly struct, so enumerating the span by value
    /// trips EPS06.
    /// </summary>
    private static RagError? Validate(RetrievalOptions options, CallBudgetOptions? budgets)
    {
        var result = OptionsValidator.Validate(options);
        var mapped = CallBudgetTelemetry.Validate(options.MaxLlmCalls, options.MaxLlmTokens, budgets);
        if (result.IsValid && mapped.Count == 0)
            return null;

        var failures = result.Failures;
        for (var i = 0; i < failures.Length; i++)
            mapped.Add(new Models.ValidationFailure(failures[i].PropertyName, failures[i].ErrorMessage));
        return new RagError.ValidationFailed(mapped);
    }

    /// <summary>
    /// SHA-256 8-char query hash used for both the <c>query.hash</c> span tag and the
    /// <c>query_hash</c> log scope. Internal so <see cref="Pipeline.RagPipeline"/> can reuse the
    /// same hash for its answering scope rather than computing a second one — and so the raw
    /// query text, which is PII, never has to leave this method.
    /// </summary>
    internal static string HashQuery(string query)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(query));
        return Convert.ToHexString(bytes)[..8].ToLowerInvariant();
    }
}
