using System.Text.Json;
using AiCs.Application.AiChat;
using AiCs.Application.Conversations;
using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using Compendium.Core.Results;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiCs.Infrastructure.AiChat;

public sealed class AiGenerationBackgroundService(
    IAiGenerationJobStore jobs,
    AiReplyGenerator generator,
    IConversationEventRepository conversations,
    IConversationQueries conversationQueries,
    IConversationIdGenerator ids,
    TimeProvider clock,
    IConversationRealtimePublisher realtimePublisher,
    ILogger<AiGenerationBackgroundService> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            Result<AiGenerationJob?> claimed;
            try
            {
                claimed = await jobs.ClaimNextAsync(LeaseDuration, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                LogRedactedFailure("claim");
                await DelayBeforePollingAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            if (claimed.IsFailure)
            {
                LogRedactedFailure("claim");
                await DelayBeforePollingAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            if (claimed.Value is null)
            {
                await DelayBeforePollingAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                var processed = await ProcessJobAsync(claimed.Value, stoppingToken).ConfigureAwait(false);
                if (processed.IsFailure)
                {
                    LogRedactedFailure("persistence");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                LogRedactedFailure("persistence");
            }
        }
    }

    private async Task<Result> ProcessJobAsync(
        AiGenerationJob job,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ProcessJobCoreAsync(job, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure(Error.Failure(
                "ai_generation.persistence.failed",
                "AI reply persistence failed."));
        }
    }

    private async Task<Result> ProcessJobCoreAsync(
        AiGenerationJob job,
        CancellationToken cancellationToken)
    {
        var existingReply = await conversations.HasAiReplyAsync(
                job.ConversationId,
                job.SourceMessageId,
                cancellationToken)
            .ConfigureAwait(false);
        if (existingReply.IsFailure)
        {
            return Result.Failure(existingReply.Error);
        }

        if (existingReply.Value)
        {
            return Result.Success();
        }

        var generated = await generator.GenerateAsync(job, cancellationToken).ConfigureAwait(false);
        if (generated.IsFailure)
        {
            return Result.Failure(generated.Error);
        }

        var existingReplyAfterGeneration = await conversations.HasAiReplyAsync(
                job.ConversationId,
                job.SourceMessageId,
                cancellationToken)
            .ConfigureAwait(false);
        if (existingReplyAfterGeneration.IsFailure)
        {
            return Result.Failure(existingReplyAfterGeneration.Error);
        }

        if (existingReplyAfterGeneration.Value)
        {
            return Result.Success();
        }

        var loaded = await conversations.LoadAsync(job.ConversationId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsFailure)
        {
            return Result.Failure(loaded.Error);
        }

        var existingReplyAfterLoad = await conversations.HasAiReplyAsync(
                job.ConversationId,
                job.SourceMessageId,
                cancellationToken)
            .ConfigureAwait(false);
        if (existingReplyAfterLoad.IsFailure)
        {
            return Result.Failure(existingReplyAfterLoad.Error);
        }

        if (existingReplyAfterLoad.Value)
        {
            return Result.Success();
        }

        var aggregate = loaded.Value;
        var messageId = await ids.NextMessageIdAsync(cancellationToken).ConfigureAwait(false);
        if (messageId.IsFailure)
        {
            return Result.Failure(messageId.Error);
        }

        var eventId = Guid.NewGuid();
        var eventVersion = checked(aggregate.AggregateVersion + 1);
        var payload = JsonSerializer.SerializeToUtf8Bytes(
            new MessageCreatedPayload(
                messageId.Value,
                generated.Value.Content,
                null,
                null,
                null,
                null,
                null,
                SourcesUsed: "",
                IsAiGenerationFailed: generated.Value.IsAiGenerationFailed,
                ReplyToMessageId: job.SourceMessageId),
            JsonOptions);
        var protectedPayload = await conversations.ProtectPayloadAsync(
                job.ConversationId,
                eventId,
                eventVersion,
                ConversationMessageCreatedEvent.EventName,
                payload,
                cancellationToken)
            .ConfigureAwait(false);
        if (protectedPayload.IsFailure)
        {
            return Result.Failure(protectedPayload.Error);
        }

        var reply = aggregate.CreateAiReply(
            job.SourceMessageId,
            eventId,
            protectedPayload.Value,
            clock.GetUtcNow());
        if (reply.IsFailure)
        {
            return Result.Failure(reply.Error);
        }

        var append = await conversations.AppendAsync(
                aggregate,
                eventVersion - 1,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return append;
        }

        var projected = await conversations.WaitForProjectionAsync(
                ConversationAggregate.StreamId(job.ConversationId),
                eventVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (projected.IsFailure)
        {
            return projected;
        }

        var persistedMessage = await conversationQueries.MessageAsync(
                job.ConversationId,
                messageId.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (persistedMessage.IsFailure)
        {
            return Result.Failure(persistedMessage.Error);
        }

        try
        {
            await realtimePublisher.PublishAsync(
                    new ConversationRealtimeEvent(
                        "new_message",
                        job.ConversationId,
                        persistedMessage.Value),
                    RealtimeAudience.Conversation,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            LogRedactedFailure("realtime");
        }

        return Result.Success();
    }

    private async Task DelayBeforePollingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void LogRedactedFailure(string category) =>
        logger.LogWarning(
            "AI generation work failed in redacted category {FailureCategory}.",
            category);
}
