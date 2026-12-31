using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Application.AiConfigurations;
using Compendium.Core.Results;
using System.Security.Cryptography;
using System.Text.Json;

namespace AiCs.Application.Conversations;

public sealed class ConversationCommandService(
    TimeProvider clock,
    IConversationIdGenerator ids,
    IConversationEventRepository repository,
    IConversationQueries queries,
    IVisitorConversationLock visitorLock,
    IConversationRealtimePublisher realtimePublisher,
    IAiConfigurationQueries aiConfigurations)
{
    private static Error Forbidden => Error.Failure("conversation.forbidden", "无权限访问该会话");

    public async Task<Result<InitializedConversation>> InitializeAsync(
        InitializeConversationRequest request, VisitorMetadata metadata, CancellationToken cancellationToken)
    {
        var validation = request.Validate();
        if (validation.IsFailure)
        {
            return Result.Failure<InitializedConversation>(validation.Error);
        }

        await using var lease = await visitorLock.AcquireAsync(request.VisitorId, cancellationToken);
        var open = await queries.FindOpenAsync(request.VisitorId, cancellationToken);
        if (open.IsFailure)
        {
            return Result.Failure<InitializedConversation>(open.Error);
        }

        if (open.Value is { } existing)
        {
            return await ResumeAsync(existing, metadata, request, cancellationToken);
        }

        var chatMode = string.IsNullOrEmpty(request.ChatMode)
            ? ConversationAggregate.HumanChatMode
            : request.ChatMode;
        long? aiConfigId = null;
        if (chatMode == ConversationAggregate.AiChatMode)
        {
            var configuration = await ValidateAiConfigurationAsync(request.AiConfigId, cancellationToken);
            if (configuration.IsFailure)
            {
                return Result.Failure<InitializedConversation>(configuration.Error);
            }

            aiConfigId = configuration.Value;
        }

        var next = await ids.NextConversationIdAsync(cancellationToken);
        if (next.IsFailure)
        {
            return Result.Failure<InitializedConversation>(next.Error);
        }

        var id = next.Value;
        var initial = new List<MessageCreatedPayload>();
        foreach (var text in metadata.InitialMessages())
        {
            var mid = await ids.NextMessageIdAsync(cancellationToken);
            if (mid.IsFailure)
            {
                return Result.Failure<InitializedConversation>(mid.Error);
            }

            initial.Add(new(mid.Value, text, null, null, null, null, null));
        }

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var created = Guid.NewGuid();
        var payload = await ProtectAsync(id, created, 1, ConversationCreatedEvent.EventName,
            new ConversationCreatedPayload(request.VisitorId, token, metadata.Website, metadata.Referrer,
                metadata.Browser, metadata.Os, metadata.Language, metadata.IpAddress, metadata.Location, aiConfigId),
            cancellationToken);
        if (payload.IsFailure)
        {
            return Result.Failure<InitializedConversation>(payload.Error);
        }

        var messages = new List<ConversationInitialMessage>();
        foreach (var body in initial)
        {
            var eid = Guid.NewGuid();
            var protectedMessage = await ProtectAsync(id, eid, messages.Count + 2L,
                ConversationMessageCreatedEvent.EventName, body, cancellationToken);
            if (protectedMessage.IsFailure)
            {
                return Result.Failure<InitializedConversation>(protectedMessage.Error);
            }

            messages.Add(new(eid, ConversationAggregate.SystemMessageType, protectedMessage.Value));
        }

        var aggregate = ConversationAggregate.Create(
            id,
            chatMode,
            clock.GetUtcNow(),
            created,
            payload.Value,
            messages,
            aiConfigId);
        if (aggregate.IsFailure)
        {
            return Result.Failure<InitializedConversation>(aggregate.Error);
        }

        await lease.TrackCreationAsync(id, cancellationToken);
        var append = await repository.AppendAsync(aggregate.Value, 0, cancellationToken);
        if (append.IsFailure)
        {
            return Result.Failure<InitializedConversation>(append.Error);
        }

        await lease.ConfirmCreationAsync(cancellationToken);
        return Result.Success(new InitializedConversation(id, aggregate.Value.State.Status, token));
    }

    private async Task<Result<InitializedConversation>> ResumeAsync(
        ConversationDetail current,
        VisitorMetadata metadata,
        InitializeConversationRequest request,
        CancellationToken cancellationToken)
    {
        var loaded = await repository.LoadAsync(current.Id, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result.Failure<InitializedConversation>(loaded.Error);
        }

        var aggregate = loaded.Value;
        if (aggregate.State.Status != ConversationAggregate.OpenStatus)
        {
            return Result.Failure<InitializedConversation>(Error.Failure("conversation.closed", "会话已关闭"));
        }

        var requestedChatMode = string.IsNullOrEmpty(request.ChatMode)
            ? aggregate.State.ChatMode
            : request.ChatMode;
        var requestedAiConfigId = aggregate.State.AiConfigId;
        if (requestedChatMode == ConversationAggregate.AiChatMode)
        {
            var selectionChanged = aggregate.State.ChatMode != ConversationAggregate.AiChatMode
                || request.AiConfigId is > 0 && request.AiConfigId != aggregate.State.AiConfigId;
            if (selectionChanged)
            {
                var configuration = await ValidateAiConfigurationAsync(request.AiConfigId, cancellationToken);
                if (configuration.IsFailure)
                {
                    return Result.Failure<InitializedConversation>(configuration.Error);
                }

                requestedAiConfigId = configuration.Value;
            }
        }
        else if (requestedChatMode == ConversationAggregate.HumanChatMode
            && aggregate.State.ChatMode != ConversationAggregate.HumanChatMode)
        {
            requestedAiConfigId = null;
        }

        var token = await repository.ReadVisitorAccessTokenAsync(current.Id, cancellationToken);
        if (token.IsFailure)
        {
            return Result.Failure<InitializedConversation>(token.Error);
        }

        var fields = new List<ConversationMetadataField> { ConversationMetadataField.LastSeenAt };
        string? Fill(ConversationMetadataField field, string existing, string? value)
        {
            if (existing.Length != 0 || string.IsNullOrEmpty(value))
            {
                return null;
            }

            fields.Add(field);
            return value;
        }

        var body = new ConversationMetadataUpdatedPayload(
            Fill(ConversationMetadataField.Website, current.Website, metadata.Website),
            Fill(ConversationMetadataField.Referrer, current.Referrer, metadata.Referrer),
            Fill(ConversationMetadataField.Browser, current.Browser, metadata.Browser),
            Fill(ConversationMetadataField.OperatingSystem, current.Os, metadata.Os),
            Fill(ConversationMetadataField.Language, current.Language, metadata.Language),
            Fill(ConversationMetadataField.IpAddress, current.IpAddress, metadata.IpAddress),
            Fill(ConversationMetadataField.Location, current.Location, metadata.Location));
        var version = aggregate.AggregateVersion;
        var eid = Guid.NewGuid();
        var payload = await ProtectAsync(current.Id, eid, version + 1,
            ConversationMetadataUpdatedEvent.EventName, body, cancellationToken);
        if (payload.IsFailure)
        {
            return Result.Failure<InitializedConversation>(payload.Error);
        }

        var change = aggregate.UpdateMetadata(fields, eid, payload.Value, clock.GetUtcNow());
        if (change.IsFailure)
        {
            return Result.Failure<InitializedConversation>(change.Error);
        }

        if (aggregate.State.ChatMode != requestedChatMode
            || aggregate.State.AiConfigId != requestedAiConfigId)
        {
            var selection = aggregate.ChangeChatMode(
                requestedChatMode,
                requestedAiConfigId,
                Guid.NewGuid(),
                clock.GetUtcNow());
            if (selection.IsFailure)
            {
                return Result.Failure<InitializedConversation>(selection.Error);
            }
        }

        var append = await repository.AppendAsync(aggregate, version, cancellationToken);
        return append.IsFailure
            ? Result.Failure<InitializedConversation>(append.Error)
            : Result.Success(new InitializedConversation(current.Id, aggregate.State.Status, token.Value));
    }

    private async Task<Result<long>> ValidateAiConfigurationAsync(
        long? aiConfigId,
        CancellationToken cancellationToken)
    {
        if (aiConfigId is not > 0)
        {
            return Result.Failure<long>(Error.Failure(
                "conversation.ai.configuration_required",
                "AI 模式需要选择模型配置"));
        }

        var result = await aiConfigurations.FindByIdAsync(aiConfigId.Value, cancellationToken);
        if (result.IsFailure)
        {
            return Result.Failure<long>(result.Error);
        }

        if (result.Value is not { } configuration)
        {
            return Result.Failure<long>(Error.Failure(
                "conversation.ai.configuration_not_found",
                "模型配置不存在"));
        }

        if (!configuration.IsPublic)
        {
            return Result.Failure<long>(Error.Failure(
                "conversation.ai.configuration_private",
                "该模型未开放给访客使用"));
        }

        if (!configuration.IsActive)
        {
            return Result.Failure<long>(Error.Failure(
                "conversation.ai.configuration_inactive",
                "该模型配置已禁用"));
        }

        if (!string.Equals(configuration.ModelType, "text", StringComparison.Ordinal))
        {
            return Result.Failure<long>(Error.Failure(
                "conversation.ai.configuration_type_unsupported",
                "该模型配置不支持文本对话"));
        }

        return Result.Success(aiConfigId.Value);
    }

    public async Task<Result<ConversationDetail>> UpdateContactAsync(long id, string? email, string? phone,
        string? notes, ConversationActor actor, CancellationToken cancellationToken)
    {
        if (!actor.CanAccess(id))
        {
            return Result.Failure<ConversationDetail>(Forbidden);
        }

        var fields = new List<ConversationContactField>();
        if (email is not null) fields.Add(ConversationContactField.Email);
        if (phone is not null) fields.Add(ConversationContactField.Phone);
        if (notes is not null) fields.Add(ConversationContactField.Notes);
        if (fields.Count == 0)
        {
            return Result.Failure<ConversationDetail>(Error.Validation("conversation.contact.empty", "至少提供一个需要更新的字段"));
        }

        var loaded = await repository.LoadAsync(id, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result.Failure<ConversationDetail>(loaded.Error);
        }

        var version = loaded.Value.AggregateVersion;
        var eid = Guid.NewGuid();
        var payload = await ProtectAsync(id, eid, version + 1, ConversationContactUpdatedEvent.EventName,
            new ConversationContactUpdatedPayload(email?.Trim(), phone?.Trim(), notes?.Trim()), cancellationToken);
        if (payload.IsFailure)
        {
            return Result.Failure<ConversationDetail>(payload.Error);
        }

        var change = loaded.Value.UpdateContact(fields, eid, payload.Value, clock.GetUtcNow());
        if (change.IsFailure)
        {
            return Result.Failure<ConversationDetail>(change.Error);
        }

        var append = await repository.AppendAsync(loaded.Value, version, cancellationToken);
        return append.IsFailure
            ? Result.Failure<ConversationDetail>(append.Error)
            : await queries.DetailAsync(id, cancellationToken);
    }

    public async Task<Result> CloseAsync(long id, long agentId, CancellationToken cancellationToken)
    {
        if (agentId <= 0)
        {
            return Result.Failure(Forbidden);
        }

        var loaded = await repository.LoadAsync(id, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result.Failure(loaded.Error);
        }

        var version = loaded.Value.AggregateVersion;
        var close = loaded.Value.Close(clock.GetUtcNow());
        if (close.IsFailure)
        {
            return Result.Failure(close.Error);
        }

        return close.Value.Count == 0 ? Result.Success()
            : await repository.AppendAsync(loaded.Value, version, cancellationToken);
    }

    public async Task<Result> TouchVisitorAsync(long id, CancellationToken cancellationToken)
    {
        var loaded = await repository.LoadAsync(id, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result.Failure(loaded.Error);
        }

        var version = loaded.Value.AggregateVersion;
        var eventId = Guid.NewGuid();
        var payload = await ProtectAsync(id, eventId, version + 1,
            ConversationMetadataUpdatedEvent.EventName,
            new ConversationMetadataUpdatedPayload(null, null, null, null, null, null, null),
            cancellationToken);
        if (payload.IsFailure)
        {
            return Result.Failure(payload.Error);
        }

        var updated = loaded.Value.UpdateMetadata(
            [ConversationMetadataField.LastSeenAt],
            eventId,
            payload.Value,
            clock.GetUtcNow());
        if (updated.IsFailure)
        {
            return Result.Failure(updated.Error);
        }

        return await repository.AppendAsync(loaded.Value, version, cancellationToken);
    }

    public async Task<Result<MessageView?>> CreateAgentJoinedMessageAsync(
        long id,
        long agentId,
        string agentName,
        CancellationToken cancellationToken)
    {
        if (agentId <= 0)
        {
            return Result.Failure<MessageView?>(Forbidden);
        }

        var loaded = await repository.LoadAsync(id, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result.Failure<MessageView?>(loaded.Error);
        }

        var content = $"{agentName}加入了会话";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var messages = await queries.MessagesAsync(id, includeAiMessages: true, cancellationToken);
            if (messages.IsFailure)
            {
                return Result.Failure<MessageView?>(messages.Error);
            }

            if (messages.Value.Any(message =>
                    message.SenderId == agentId
                    && message.SenderIsAgent
                    && message.MessageType == ConversationAggregate.SystemMessageType
                    && message.Content == content))
            {
                return Result.Success<MessageView?>(null);
            }

            var messageId = await ids.NextMessageIdAsync(cancellationToken);
            if (messageId.IsFailure)
            {
                return Result.Failure<MessageView?>(messageId.Error);
            }

            var expectedVersion = loaded.Value.AggregateVersion;
            var eventId = Guid.NewGuid();
            var payload = await ProtectAsync(id, eventId, expectedVersion + 1,
                ConversationMessageCreatedEvent.EventName,
                new MessageCreatedPayload(messageId.Value, content, null, null, null, null, null),
                cancellationToken);
            if (payload.IsFailure)
            {
                return Result.Failure<MessageView?>(payload.Error);
            }

            var created = loaded.Value.CreateMessage(
                agentId,
                senderIsAgent: true,
                ConversationAggregate.SystemMessageType,
                eventId,
                payload.Value,
                clock.GetUtcNow());
            if (created.IsFailure)
            {
                return Result.Failure<MessageView?>(created.Error);
            }

            var append = await repository.AppendAsync(loaded.Value, expectedVersion, cancellationToken);
            if (append.IsSuccess)
            {
                var persisted = await queries.MessageAsync(id, messageId.Value, cancellationToken);
                if (persisted.IsFailure)
                {
                    return Result.Failure<MessageView?>(persisted.Error);
                }

                await realtimePublisher.PublishAsync(
                    new ConversationRealtimeEvent("new_message", id, persisted.Value),
                    RealtimeAudience.Conversation,
                    cancellationToken);
                return Result.Success<MessageView?>(persisted.Value);
            }

            var refreshed = await repository.LoadAsync(id, cancellationToken);
            if (refreshed.IsFailure)
            {
                return Result.Failure<MessageView?>(refreshed.Error);
            }

            if (refreshed.Value.AggregateVersion == expectedVersion || attempt == 1)
            {
                return Result.Failure<MessageView?>(append.Error);
            }

            var visible = await repository.WaitForProjectionAsync(
                ConversationAggregate.StreamId(id),
                refreshed.Value.AggregateVersion,
                cancellationToken);
            if (visible.IsFailure)
            {
                return Result.Failure<MessageView?>(visible.Error);
            }

            loaded = refreshed;
        }

        throw new InvalidOperationException("The agent-join message retry loop exited unexpectedly.");
    }

    public async Task<Result<MessageView>> CreateMessageAsync(CreateMessageRequest request, ConversationActor actor,
        string? visitorToken, CancellationToken cancellationToken)
    {
        var id = request.ConversationId;
        if (!actor.CanAccess(id) || request.SenderIsAgent && !actor.IsAgent)
        {
            return Result.Failure<MessageView>(Forbidden);
        }

        if (!actor.IsAgent)
        {
            var valid = await queries.ValidateTokenAsync(id, visitorToken ?? "", cancellationToken);
            if (valid.IsFailure || !valid.Value)
            {
                return Result.Failure<MessageView>(valid.IsFailure ? valid.Error : Forbidden);
            }
        }

        if (string.IsNullOrEmpty(request.Content) && request.FileUrl is null)
        {
            return Result.Failure<MessageView>(Error.Validation("message.empty", "消息内容或文件不能同时为空"));
        }

        var loaded = await repository.LoadAsync(id, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result.Failure<MessageView>(loaded.Error);
        }

        if (request.NeedWebSearch)
        {
            if (request.SenderIsAgent && loaded.Value.State.Status == ConversationAggregate.ClosedStatus)
            {
                return Result.Failure<MessageView>(Error.Failure("conversation.closed", "会话已关闭"));
            }

            return Result.Failure<MessageView>(Error.Failure(
                "message.web_search.unsupported",
                "联网搜索暂未实现"));
        }

        var mid = await ids.NextMessageIdAsync(cancellationToken);
        if (mid.IsFailure)
        {
            return Result.Failure<MessageView>(mid.Error);
        }

        var version = loaded.Value.AggregateVersion;
        var eid = Guid.NewGuid();
        var payload = await ProtectAsync(id, eid, version + 1, ConversationMessageCreatedEvent.EventName,
            new MessageCreatedPayload(mid.Value, request.Content, request.FileUrl, request.FileType,
                request.FileName, request.FileSize, request.MimeType), cancellationToken);
        if (payload.IsFailure)
        {
            return Result.Failure<MessageView>(payload.Error);
        }

        var change = loaded.Value.CreateMessage(request.SenderIsAgent ? actor.AgentId : 0,
            request.SenderIsAgent, ConversationAggregate.UserMessageType, eid, payload.Value, clock.GetUtcNow());
        if (change.IsFailure)
        {
            return Result.Failure<MessageView>(change.Error);
        }

        var append = await repository.AppendAsync(loaded.Value, version, cancellationToken);
        if (append.IsFailure)
        {
            return Result.Failure<MessageView>(append.Error);
        }

        var message = await queries.MessageAsync(id, mid.Value, cancellationToken);
        if (message.IsFailure)
        {
            return Result.Failure<MessageView>(message.Error);
        }

        var realtimeEvent = new ConversationRealtimeEvent("new_message", id, message.Value);
        await realtimePublisher.PublishAsync(realtimeEvent, RealtimeAudience.Conversation, cancellationToken);
        if (message.Value.ChatMode == "human")
        {
            await realtimePublisher.PublishAsync(realtimeEvent, RealtimeAudience.AllAgents, cancellationToken);
        }

        return message;
    }

    public async Task<Result<MessagesReadView>> MarkMessagesReadAsync(long id, bool readerIsAgent,
        ConversationActor actor, CancellationToken cancellationToken)
    {
        if (!actor.CanAccess(id) || readerIsAgent && !actor.IsAgent)
        {
            return Result.Failure<MessagesReadView>(Forbidden);
        }

        var loaded = await repository.LoadAsync(id, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result.Failure<MessagesReadView>(loaded.Error);
        }

        var version = loaded.Value.AggregateVersion;
        var visible = await repository.WaitForProjectionAsync(ConversationAggregate.StreamId(id), version, cancellationToken);
        if (visible.IsFailure)
        {
            return Result.Failure<MessagesReadView>(visible.Error);
        }

        var unread = await queries.UnreadIdsAsync(id, readerIsAgent, cancellationToken);
        if (unread.IsFailure)
        {
            return Result.Failure<MessagesReadView>(unread.Error);
        }

        if (unread.Value.Count == 0)
        {
            // Go returns time.Time{} for a read that updated no messages.
            return Result.Success(new MessagesReadView(id, [], 0, 0, DateTimeOffset.MinValue));
        }

        var now = clock.GetUtcNow();
        var change = loaded.Value.MarkMessagesRead(unread.Value, readerIsAgent, now);
        if (change.IsFailure)
        {
            return Result.Failure<MessagesReadView>(change.Error);
        }

        var append = await repository.AppendAsync(loaded.Value, version, cancellationToken);
        if (append.IsFailure)
        {
            return Result.Failure<MessagesReadView>(append.Error);
        }

        var result = await queries.ReadResultAsync(id, readerIsAgent, unread.Value, now, cancellationToken);
        if (result.IsFailure)
        {
            return Result.Failure<MessagesReadView>(result.Error);
        }

        await realtimePublisher.PublishAsync(
            new ConversationRealtimeEvent(
                "messages_read",
                id,
                new MessagesReadRealtimeData(
                    id,
                    result.Value.MessageIds,
                    readerIsAgent,
                    result.Value.ReadAt,
                    result.Value.UnreadCount)),
            RealtimeAudience.Conversation,
            cancellationToken);
        return result;
    }

    private async Task<Result<ProtectedPayload>> ProtectAsync<T>(long id, Guid eventId, long version,
        string type, T body, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, JsonSerializerOptions.Web);
        try
        {
            return await repository.ProtectPayloadAsync(id, eventId, version, type, bytes, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
