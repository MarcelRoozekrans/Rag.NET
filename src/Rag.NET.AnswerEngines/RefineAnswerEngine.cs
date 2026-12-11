using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Rag.NET.Abstractions;
using Rag.NET.AnswerEngines;
using Rag.NET.Models;
using Rag.NET.Models.Options;
using Rag.NET.QueryTechniques.ContextualCompression;

namespace Rag.NET.AnswerGeneration;

/// <summary>
/// Generates an initial answer from the first source chunk, then iteratively refines it
/// with each subsequent chunk. Sequential by design.
/// </summary>
public sealed class RefineAnswerEngine(
    IChatClient chatClient,
    ILogger<RefineAnswerEngine> logger,
    IConversationMemory? memory = null,
    IContextualCompressor? compressor = null) : IAnswerEngine
{
    private const string DefaultInitialPrompt =
        "Answer this question using only the following context.\n\n" +
        "Context:\n{chunk}\n\nQuestion: {query}";

    private const string DefaultRefinePrompt =
        "Given the existing answer below and new context, refine the answer if the new\n" +
        "context adds useful information. If it adds nothing new, return the existing\n" +
        "answer unchanged.\n\n" +
        "Existing answer: {answer}\n\nNew context:\n{chunk}\n\nQuestion: {query}";

    /// <summary>
    /// Factory that constructs a <see cref="RefineAnswerEngine"/> by resolving all dependencies
    /// from the provided <see cref="IServiceProvider"/>. Centralizes dependency wiring so new
    /// optional dependencies added to the constructor are threaded through automatically at
    /// every registration site.
    /// </summary>
    public static RefineAnswerEngine CreateFromServices(IServiceProvider serviceProvider) =>
        new(
            serviceProvider.GetRequiredService<IChatClient>(),
            serviceProvider.GetService<ILogger<RefineAnswerEngine>>()
                ?? NullLogger<RefineAnswerEngine>.Instance,
            serviceProvider.GetService<IConversationMemory>(),
            serviceProvider.GetService<IContextualCompressor>());

    /// <remarks>
    /// Runs in an uncapped call scope, or the caller's, so <c>UseCallBudgets</c> with <c>Strict</c>
    /// lets a direct call through (#1106).
    /// </remarks>
    public async Task<RagResponse> AskAsync(
        string query,
        IReadOnlyList<SearchResult> sources,
        RagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var budget = LlmCallScope.BeginUncapped();
        var opts = options ?? new RagOptions();
        var refineOpts = opts.RefineOptions ?? new RefineOptions();
        var chatOptions = BuildChatOptions(opts);

        sources = await MaybeCompressAsync(sources, query, opts, cancellationToken).ConfigureAwait(false);

        var initialPrompt = refineOpts.InitialPromptTemplate ?? DefaultInitialPrompt;
        var refinePrompt = refineOpts.RefinePromptTemplate ?? DefaultRefinePrompt;

        if (sources.Count == 0)
            return new RagResponse { Answer = string.Empty, Sources = sources };

        // Process conversation history once for reuse across all calls
        var processedHistory = await ProcessHistoryAsync(opts, cancellationToken).ConfigureAwait(false);

        // Initial call on first chunk — always propagates on failure
        var firstChunk = sources[0];
        var initialText = initialPrompt
            .Replace("{chunk}", firstChunk.CompressedText ?? firstChunk.Chunk.Text)
            .Replace("{query}", query);

        var initialMessages = BuildMessages(initialText, opts, processedHistory);
        var initialResponse = await chatClient.GetResponseAsync(initialMessages, chatOptions, cancellationToken).ConfigureAwait(false);
        var currentAnswer = initialResponse.Text ?? string.Empty;

        // Refine with remaining chunks sequentially
        for (var i = 1; i < sources.Count; i++)
        {
            var source = sources[i];
            try
            {
                var refineText = refinePrompt
                    .Replace("{answer}", currentAnswer)
                    .Replace("{chunk}", source.CompressedText ?? source.Chunk.Text)
                    .Replace("{query}", query);

                var refineMessages = BuildMessages(refineText, opts, processedHistory);
                var refineResponse = await chatClient.GetResponseAsync(refineMessages, chatOptions, cancellationToken).ConfigureAwait(false);
                currentAnswer = refineResponse.Text ?? currentAnswer;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            // A deliberate refusal is not a model failure: it fails the query instead of degrading it (#948),
            // unless it allows degradation, as a spent per-operation call budget does (#1106).
            catch (CallRefusedException refusal) when (!refusal.AllowsDegradation) { throw; }
            catch (Exception ex)
            {
                AnswerEngineLog.RefineStepFailed(logger, source.Chunk.DocumentId.ToString(), ex);
            }
        }

        return new RagResponse
        {
            Answer = currentAnswer,
            Sources = sources,
        };
    }

    public async IAsyncEnumerable<RagStreamingUpdate> AskStreamingAsync(
        string query,
        IReadOnlyList<SearchResult> sources,
        RagOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Delegate to AskAsync so compression happens exactly once (inside AskAsync).
        // The returned response.Sources reflects the post-compression list.
        var response = await AskAsync(query, sources, options, cancellationToken).ConfigureAwait(false);
        yield return new RagStreamingUpdate { Sources = response.Sources };
        yield return new RagStreamingUpdate { TextDelta = response.Answer };
    }

    /// <summary>Applies contextual compression when configured and not skipped for this call.</summary>
    private async ValueTask<IReadOnlyList<SearchResult>> MaybeCompressAsync(
        IReadOnlyList<SearchResult> sources,
        string query,
        RagOptions opts,
        CancellationToken cancellationToken)
    {
        if (compressor is null || opts.SkipCompression)
        {
            return sources;
        }

        return await compressor.CompressAsync(sources, query, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ChatMessage>?> ProcessHistoryAsync(RagOptions opts, CancellationToken cancellationToken)
    {
        if (opts.ConversationHistory is not { Count: > 0 })
            return null;

        IReadOnlyList<ChatMessage> history = opts.ConversationHistory as IReadOnlyList<ChatMessage> ?? opts.ConversationHistory.ToList();

        if (memory is null)
            return history;

        return await memory.ProcessAsync(history, cancellationToken).ConfigureAwait(false);
    }

    private static List<ChatMessage> BuildMessages(string userText, RagOptions opts, IReadOnlyList<ChatMessage>? processedHistory)
    {
        var messages = new List<ChatMessage>();
        if (opts.SystemPrompt is not null)
            messages.Add(new ChatMessage(ChatRole.System, opts.SystemPrompt));
        if (processedHistory is { Count: > 0 })
            messages.AddRange(processedHistory);
        messages.Add(new ChatMessage(ChatRole.User, userText));
        return messages;
    }

    private static ChatOptions BuildChatOptions(RagOptions opts)
    {
        var chatOptions = new ChatOptions();
        if (opts.Temperature.HasValue)
            chatOptions.Temperature = opts.Temperature.Value;
        return chatOptions;
    }
}
