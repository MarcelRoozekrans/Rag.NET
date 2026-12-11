using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Models;
using Rag.NET.Models.Options;

namespace Rag.NET.Resilience;

/// <summary>
/// An <see cref="IChatClient"/> decorator that counts chat calls and tokens against the current
/// <see cref="LlmCallScope"/> and refuses a call once the scope's cap is spent (#1106).
/// </summary>
/// <remarks>
/// <para>
/// The cap is the scope's own, when it was opened with one, else the <see cref="CallBudgetOptions"/>
/// default for its kind. Answer and uncapped scopes have none. A call is admitted atomically, so
/// concurrent calls in one scope never exceed the call cap. The token cap is checked before each
/// call against the tokens recorded so far, so a scope can go over it by the calls in flight.
/// </para>
/// <para>
/// A call that fails still counts: it was made. Tokens come from <see cref="ChatResponse.Usage"/>,
/// its total or else input plus output, and are estimated with the cl100k tokenizer when the
/// provider reports neither. A stream counts as one call and records its tokens when it completes.
/// </para>
/// </remarks>
public sealed partial class CallBudgetChatClient : IChatClient
{
    private readonly IChatClient _inner;
    private readonly CallBudgetOptions _options;
    private readonly ILogger _logger;

    /// <summary>Creates the decorator.</summary>
    /// <param name="inner">The client to decorate; not owned.</param>
    /// <param name="options">The default caps per scope kind, and strict mode.</param>
    /// <param name="logger">Logs refused calls.</param>
    public CallBudgetChatClient(IChatClient inner, CallBudgetOptions options, ILogger<CallBudgetChatClient>? logger = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? NullLogger<CallBudgetChatClient>.Instance;
    }

    /// <inheritdoc/>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var scope = Admit();
        if (scope is null)
            return await _inner.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);

        var messageList = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var response = await _inner.GetResponseAsync(messageList, options, cancellationToken).ConfigureAwait(false);
        scope.RecordTokens(CountTokens(messageList, response.Text, response.Usage));
        return response;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var scope = Admit();
        if (scope is null)
        {
            await foreach (var update in _inner.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
                yield return update;
            yield break;
        }

        var messageList = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
        var text = new StringBuilder();
        UsageDetails? usage = null;
        await foreach (var update in _inner.GetStreamingResponseAsync(messageList, options, cancellationToken).ConfigureAwait(false))
        {
            foreach (var content in update.Contents)
            {
                // Each report adds to the total, as ChatResponseExtensions aggregates updates.
                if (content is UsageContent reported)
                    (usage ??= new UsageDetails()).Add(reported.Details);
            }

            text.Append(update.Text);
            yield return update;
        }

        scope.RecordTokens(CountTokens(messageList, text.ToString(), usage));
    }

    /// <summary>Admits the call against the current scope, or refuses it.</summary>
    /// <returns>The scope to record tokens against, or <see langword="null"/> when the call runs unscoped.</returns>
    private LlmCallScope? Admit()
    {
        var scope = LlmCallScope.Current;
        if (scope is null)
        {
            if (_options.Strict)
            {
                LogUnbudgetedCallRefused(_logger);
                throw new UnbudgetedCallException();
            }

            return null;
        }

        var (maxCalls, maxTokens) = scope.Kind switch
        {
            LlmCallScopeKind.Query => (scope.MaxCalls ?? _options.MaxCallsPerQuery, scope.MaxTokens ?? _options.MaxTokensPerQuery),
            LlmCallScopeKind.Document => (scope.MaxCalls ?? _options.MaxCallsPerDocument, scope.MaxTokens ?? _options.MaxTokensPerDocument),
            _ => ((int?)null, (int?)null),
        };

        scope.NoteTokenLimit(maxTokens);
        if (maxTokens is { } tokenCap && scope.TokensSpent >= tokenCap)
            throw Refuse(scope, CallBudgetLimit.Tokens, tokenCap, scope.TokensSpent);

        if (!scope.TryReserveCall(maxCalls))
            throw Refuse(scope, CallBudgetLimit.Calls, maxCalls!.Value, scope.CallsSpent);

        return scope;
    }

    private CallBudgetExhaustedException Refuse(LlmCallScope scope, CallBudgetLimit limit, long cap, long spent)
    {
        LogBudgetSpent(_logger, scope.Kind, spent, limit, cap);
        return new CallBudgetExhaustedException(scope.Kind, limit, cap, spent);
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A chat call outside any LlmCallScope was refused: UseCallBudgets is strict.")]
    private static partial void LogUnbudgetedCallRefused(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "A chat call was refused: the {ScopeKind} call budget has spent {Spent} {Limit} against a cap of {Cap}.")]
    private static partial void LogBudgetSpent(ILogger logger, LlmCallScopeKind scopeKind, long spent, CallBudgetLimit limit, long cap);

    private static long CountTokens(IEnumerable<ChatMessage> messages, string? responseText, UsageDetails? usage) =>
        usage switch
        {
            { TotalTokenCount: { } total } => total,
            { InputTokenCount: { } input, OutputTokenCount: { } output } => input + output,
            _ => CostAccounting.CountMessageTokens(messages) + CostAccounting.CountTokens(responseText),
        };

    /// <inheritdoc/>
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this)
            ? this
            : _inner.GetService(serviceType, serviceKey);
    }

    /// <inheritdoc/>
    public void Dispose() { /* the inner client is externally owned */ }
}
