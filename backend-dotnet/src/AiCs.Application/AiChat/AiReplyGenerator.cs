using AiCs.Application.AiConfigurations;
using AiCs.Application.Conversations;
using AiCs.Application.Prompts;
using Compendium.Core.Results;
using Microsoft.Extensions.AI;

namespace AiCs.Application.AiChat;

public interface IAiChatClientFactory
{
    IChatClient Create(string apiUrl, string apiKey);
}

public sealed record AiReplyGenerationResult(string Content, bool IsAiGenerationFailed);

public sealed class AiReplyGenerator(
    IAiConfigurationEventRepository configurations,
    IConversationQueries conversations,
    IPromptSettingsQueries prompts,
    IAiChatClientFactory chatClients)
{
    private const int PersistedHistoryWindow = 10;

    public async Task<Result<AiReplyGenerationResult>> GenerateAsync(
        AiGenerationJob job,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        var fallback = await GetFailureReplyAsync(cancellationToken).ConfigureAwait(false);
        if (job.SourceMessageId <= 0 || job.ConversationId <= 0 || job.AiConfigurationId <= 0)
        {
            return Result.Failure<AiReplyGenerationResult>(Error.Validation(
                "ai_generation_job.invalid",
                "The AI generation job is invalid."));
        }

        AiConfigurationSnapshot snapshot;
        try
        {
            var configuration = await configurations.LoadAsync(job.AiConfigurationId, cancellationToken)
                .ConfigureAwait(false);
            if (configuration.IsFailure)
            {
                return FailedReply(fallback);
            }

            snapshot = configuration.Value;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return FailedReply(fallback);
        }

        var payload = snapshot.Payload;
        if (snapshot.Aggregate.Id != job.AiConfigurationId
            || snapshot.Aggregate.IsDeleted
            || !payload.IsActive
            || !string.Equals(payload.ModelType, "text", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(payload.ApiUrl)
            || string.IsNullOrWhiteSpace(payload.ApiKey)
            || string.IsNullOrWhiteSpace(payload.Model))
        {
            return FailedReply(fallback);
        }

        Result<IReadOnlyList<MessageView>> persistedMessages;
        try
        {
            persistedMessages = await conversations.MessagesAsync(
                    job.ConversationId,
                    includeAiMessages: true,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<AiReplyGenerationResult>(Error.Failure(
                "conversation.messages.unavailable",
                "Conversation history could not be loaded."));
        }
        if (persistedMessages.IsFailure)
        {
            return Result.Failure<AiReplyGenerationResult>(persistedMessages.Error);
        }

        var sourceIndex = -1;
        for (var index = 0; index < persistedMessages.Value.Count; index++)
        {
            if (persistedMessages.Value[index].Id == job.SourceMessageId)
            {
                sourceIndex = index;
                break;
            }
        }

        if (sourceIndex < 0)
        {
            return Result.Failure<AiReplyGenerationResult>(Error.Failure(
                "conversation.message.not_found",
                "The source message for AI generation was not found."));
        }

        var sourceMessage = persistedMessages.Value[sourceIndex];
        var firstHistoryIndex = Math.Max(0, sourceIndex - (PersistedHistoryWindow - 1));
        var messages = new List<ChatMessage>(PersistedHistoryWindow + 1)
        {
            new(ChatRole.System, await GetNoKbPromptAsync(sourceMessage.Content, cancellationToken)
                .ConfigureAwait(false))
        };
        for (var index = firstHistoryIndex; index < sourceIndex; index++)
        {
            var message = persistedMessages.Value[index];
            if (message.MessageType == "system_message")
            {
                continue;
            }

            messages.Add(new ChatMessage(
                message.SenderIsAgent ? ChatRole.Assistant : ChatRole.User,
                message.Content));
        }

        messages.Add(new ChatMessage(ChatRole.User, sourceMessage.Content));

        try
        {
            using var client = chatClients.Create(payload.ApiUrl, payload.ApiKey);
            var response = await client.GetResponseAsync(
                    messages,
                    new ChatOptions { ModelId = payload.Model },
                    cancellationToken)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(response.Text)
                ? FailedReply(fallback)
                : Result.Success(new AiReplyGenerationResult(response.Text, false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return FailedReply(fallback);
        }
    }

    private async Task<string> GetNoKbPromptAsync(
        string userMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            var configured = await prompts.GetValueAsync("no_kb_prompt", cancellationToken)
                .ConfigureAwait(false);
            var template = configured.IsSuccess && configured.Value.Length > 0
                ? configured.Value
                : PromptSettingsDefaults.NoKbPrompt;
            return template.Replace("{{user_message}}", userMessage, StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return PromptSettingsDefaults.NoKbPrompt.Replace(
                "{{user_message}}",
                userMessage,
                StringComparison.Ordinal);
        }
    }

    private async Task<string> GetFailureReplyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var configured = await prompts.GetValueAsync("ai_fail_reply", cancellationToken)
                .ConfigureAwait(false);
            return configured.IsSuccess && !string.IsNullOrWhiteSpace(configured.Value)
                ? configured.Value.Trim()
                : PromptSettingsDefaults.AiFailReply;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return PromptSettingsDefaults.AiFailReply;
        }
    }

    private static Result<AiReplyGenerationResult> FailedReply(string content) =>
        Result.Success(new AiReplyGenerationResult(content, true));
}
