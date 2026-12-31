using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;

namespace AiCs.Domain.Conversations;

public sealed class ConversationAggregate
{
    public const string AggregateType = "conversation";
    public const string OpenStatus = "open";
    public const string ClosedStatus = "closed";
    public const string HumanChatMode = "human";
    public const string AiChatMode = "ai";
    public const string SystemMessageType = "system_message";
    public const string UserMessageType = "user_message";

    private readonly List<DomainEventBase> _pendingEvents = [];

    private ConversationAggregate(
        long conversationId,
        string chatMode,
        DateTimeOffset createdAt,
        long? aiConfigId)
    {
        State = new ConversationState(
            conversationId,
            OpenStatus,
            chatMode,
            null,
            createdAt,
            createdAt,
            0,
            aiConfigId);
    }

    public static string StreamId(long id) => $"conversation:{id}";

    public ConversationState State { get; private set; }

    public long Id => State.ConversationId;

    public long AggregateVersion => State.AggregateVersion;

    public IReadOnlyList<DomainEventBase> PendingEvents => _pendingEvents;

    public static Result<ConversationAggregate> Create(
        long id,
        string? chatMode,
        DateTimeOffset occurredOn,
        Guid eventId,
        ProtectedPayload protectedPayload,
        IReadOnlyList<ConversationInitialMessage>? initialMessages = null,
        long? aiConfigId = null)
    {
        if (id <= 0)
        {
            return Result.Failure<ConversationAggregate>(Error.Validation(
                "conversation.create.id_invalid",
                "A positive conversation ID is required."));
        }

        if (protectedPayload is null)
        {
            return Result.Failure<ConversationAggregate>(Error.Validation(
                "conversation.create.payload_required",
                "A protected conversation payload is required."));
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<ConversationAggregate>(Error.Validation(
                "conversation.create.event_id_invalid",
                "A non-empty creation event ID is required."));
        }

        var resolvedChatMode = string.IsNullOrEmpty(chatMode) ? HumanChatMode : chatMode;
        if (resolvedChatMode is not (HumanChatMode or AiChatMode))
        {
            return Result.Failure<ConversationAggregate>(Error.Validation(
                "conversation.create.chat_mode_invalid",
                "Chat mode must be human or ai."));
        }

        if (!IsValidAiSelection(resolvedChatMode, aiConfigId))
        {
            return Result.Failure<ConversationAggregate>(Error.Validation(
                resolvedChatMode == AiChatMode
                    ? "conversation.create.ai_config_required"
                    : "conversation.create.ai_config_invalid",
                "AI conversations require a positive configuration ID; human conversations cannot select one."));
        }

        if (initialMessages is not null
            && initialMessages.Any(message =>
                message is null
                || message.EventId == Guid.Empty
                || !IsValidMessageType(message.MessageType)
                || message.ProtectedPayload is null))
        {
            return Result.Failure<ConversationAggregate>(Error.Validation(
                "conversation.create.initial_message_invalid",
                "Initial messages require a message type and protected payload."));
        }

        var conversation = new ConversationAggregate(id, resolvedChatMode, occurredOn, aiConfigId);
        conversation.AddEvent(new ConversationCreatedEvent(
            eventId,
            id,
            1,
            occurredOn,
            resolvedChatMode,
            protectedPayload,
            aiConfigId));

        if (initialMessages is not null)
        {
            foreach (var message in initialMessages)
            {
                conversation.AddEvent(new ConversationMessageCreatedEvent(
                    message.EventId,
                    id,
                    checked(conversation.AggregateVersion + 1),
                    occurredOn,
                    senderId: 0,
                    senderIsAgent: false,
                    message.MessageType,
                    message.ProtectedPayload));
            }
        }

        return Result.Success(conversation);
    }

    public static Result<ConversationAggregate> Restore(
        long id,
        IEnumerable<DomainEventBase> events)
    {
        if (id <= 0 || events is null)
        {
            return InvalidHistory<ConversationAggregate>();
        }

        var history = events.ToArray();
        if (history.Length == 0 || history[0] is not ConversationCreatedEvent created)
        {
            return InvalidHistory<ConversationAggregate>();
        }

        var conversation = new ConversationAggregate(id, created.ChatMode, created.OccurredOn, created.AiConfigId);
        foreach (var domainEvent in history)
        {
            var applyResult = conversation.Apply(domainEvent);
            if (applyResult.IsFailure)
            {
                return Result.Failure<ConversationAggregate>(applyResult.Error);
            }
        }

        return Result.Success(conversation);
    }

    public Result<IReadOnlyList<DomainEventBase>> UpdateMetadata(
        IReadOnlyCollection<ConversationMetadataField>? updatedFields,
        Guid eventId,
        ProtectedPayload? protectedPayload,
        DateTimeOffset occurredOn)
    {
        var fields = updatedFields?.Distinct().ToArray() ?? [];
        if (fields.Length == 0)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        var fieldNames = fields.Select(MetadataFieldName).ToArray();
        if (fieldNames.Any(string.IsNullOrEmpty))
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.metadata.field_invalid",
                "A metadata field is invalid."));
        }

        if (protectedPayload is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.metadata.payload_required",
                "A protected metadata payload is required."));
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.metadata.event_id_invalid",
                "A non-empty metadata event ID is required."));
        }

        AddEvent(new ConversationMetadataUpdatedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn,
            fieldNames,
            protectedPayload));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> UpdateContact(
        IReadOnlyCollection<ConversationContactField>? updatedFields,
        Guid eventId,
        ProtectedPayload? protectedPayload,
        DateTimeOffset occurredOn)
    {
        var fields = updatedFields?.Distinct().ToArray() ?? [];
        if (fields.Length == 0)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        var fieldNames = fields.Select(ContactFieldName).ToArray();
        if (fieldNames.Any(string.IsNullOrEmpty))
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.contact.field_invalid",
                "A contact field is invalid."));
        }

        if (protectedPayload is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.contact.payload_required",
                "A protected contact payload is required."));
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.contact.event_id_invalid",
                "A non-empty contact event ID is required."));
        }

        AddEvent(new ConversationContactUpdatedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn,
            fieldNames,
            protectedPayload));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> Close(DateTimeOffset occurredOn)
    {
        if (State.Status == ClosedStatus)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        AddEvent(new ConversationClosedEvent(Id, checked(AggregateVersion + 1), occurredOn));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> ChangeChatMode(
        string chatMode,
        long? aiConfigId,
        Guid eventId,
        DateTimeOffset occurredOn)
    {
        if (!IsValidChatMode(chatMode) || !IsValidAiSelection(chatMode, aiConfigId))
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.selection.invalid",
                "The selected chat mode and AI configuration are inconsistent."));
        }

        if (chatMode == State.ChatMode && aiConfigId == State.AiConfigId)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.selection.event_id_invalid",
                "A non-empty selection event ID is required."));
        }

        AddEvent(new ConversationModeChangedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn,
            chatMode,
            aiConfigId));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> CreateMessage(
        long senderId,
        bool senderIsAgent,
        string messageType,
        Guid eventId,
        ProtectedPayload protectedPayload,
        DateTimeOffset occurredOn)
    {
        if (senderId < 0 || senderIsAgent && senderId == 0)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.message.sender_invalid",
                "A valid sender ID is required."));
        }

        if (!IsValidMessageType(messageType))
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.message.type_required",
                "Message type must be system_message or user_message."));
        }

        if (protectedPayload is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.message.payload_required",
                "A protected message payload is required."));
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.message.event_id_invalid",
                "A non-empty message event ID is required."));
        }

        if (State.Status == ClosedStatus && senderIsAgent)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Failure(
                "conversation.closed",
                "An agent cannot send a message to a closed conversation."));
        }

        AddEvent(new ConversationMessageCreatedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn,
            senderId,
            senderIsAgent,
            messageType,
            protectedPayload));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> CreateAiReply(
        long sourceMessageId,
        Guid eventId,
        ProtectedPayload? protectedPayload,
        DateTimeOffset occurredOn)
    {
        if (sourceMessageId <= 0)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.ai_reply.source_invalid",
                "AI replies require a positive source message ID."));
        }

        if (State.Status == ClosedStatus)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Failure(
                "conversation.closed",
                "An AI reply cannot be added to a closed conversation."));
        }

        if (protectedPayload is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.message.payload_required",
                "A protected message payload is required."));
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.message.event_id_invalid",
                "A non-empty message event ID is required."));
        }

        AddEvent(new ConversationMessageCreatedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn,
            senderId: 0,
            senderIsAgent: true,
            UserMessageType,
            protectedPayload,
            isAiReply: true));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> MarkMessagesRead(
        IEnumerable<long>? messageIds,
        bool readerIsAgent,
        DateTimeOffset readAt)
    {
        var eligibleMessageIds = messageIds?.Distinct().ToArray() ?? [];
        if (eligibleMessageIds.Length == 0)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        if (eligibleMessageIds.Any(id => id <= 0))
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "conversation.read.message_ids_invalid",
                "Read message IDs must be positive."));
        }

        AddEvent(new ConversationMessagesReadEvent(
            Id,
            checked(AggregateVersion + 1),
            readAt,
            eligibleMessageIds,
            readerIsAgent));
        return LastEventResult();
    }

    private void AddEvent(DomainEventBase domainEvent)
    {
        var applyResult = Apply(domainEvent);
        if (applyResult.IsFailure)
        {
            throw new InvalidOperationException(applyResult.Error.Message);
        }

        _pendingEvents.Add(domainEvent);
    }

    private Result Apply(DomainEventBase domainEvent)
    {
        if (domainEvent is not ConversationDomainEvent conversationEvent
            || conversationEvent.ConversationId != Id
            || conversationEvent.AggregateId != StreamId(Id)
            || conversationEvent.AggregateType != AggregateType
            || conversationEvent.EventId == Guid.Empty
            || conversationEvent.EventVersion != 1
            || conversationEvent.AggregateVersion != checked(AggregateVersion + 1))
        {
            return InvalidHistory();
        }

        if (AggregateVersion == 0 && conversationEvent is not ConversationCreatedEvent
            || AggregateVersion > 0 && conversationEvent is ConversationCreatedEvent)
        {
            return InvalidHistory();
        }

        switch (conversationEvent)
        {
            case ConversationCreatedEvent created
                when IsValidChatMode(created.ChatMode)
                    && IsValidAiSelection(created.ChatMode, created.AiConfigId)
                    && created.ProtectedPayload is not null
                    && AggregateVersion == 0:
                State = State with
                {
                    ChatMode = created.ChatMode,
                    AiConfigId = created.AiConfigId,
                    CreatedAt = created.OccurredOn,
                    UpdatedAt = created.OccurredOn,
                    AggregateVersion = created.AggregateVersion
                };
                return Result.Success();

            case ConversationModeChangedEvent modeChanged
                when IsValidChatMode(modeChanged.ChatMode)
                    && IsValidAiSelection(modeChanged.ChatMode, modeChanged.AiConfigId):
                State = State with
                {
                    ChatMode = modeChanged.ChatMode,
                    AiConfigId = modeChanged.AiConfigId,
                    UpdatedAt = modeChanged.OccurredOn,
                    AggregateVersion = modeChanged.AggregateVersion
                };
                return Result.Success();

            case ConversationMetadataUpdatedEvent metadataUpdated
                when IsValidMetadataFields(metadataUpdated.UpdatedFields)
                    && metadataUpdated.ProtectedPayload is not null:
                State = State with
                {
                    UpdatedAt = metadataUpdated.OccurredOn,
                    AggregateVersion = metadataUpdated.AggregateVersion
                };
                return Result.Success();

            case ConversationContactUpdatedEvent contactUpdated
                when IsValidContactFields(contactUpdated.UpdatedFields)
                    && contactUpdated.ProtectedPayload is not null:
                State = State with
                {
                    UpdatedAt = contactUpdated.OccurredOn,
                    AggregateVersion = contactUpdated.AggregateVersion
                };
                return Result.Success();

            case ConversationClosedEvent when State.Status != ClosedStatus:
                State = State with
                {
                    Status = ClosedStatus,
                    UpdatedAt = conversationEvent.OccurredOn,
                    AggregateVersion = conversationEvent.AggregateVersion
                };
                return Result.Success();

            case ConversationMessageCreatedEvent message
                when (message.IsAiReply
                        ? message.SenderId == 0 && message.SenderIsAgent
                        : message.SenderId >= 0
                            && (message.SenderIsAgent ? message.SenderId > 0 : message.SenderId == 0))
                    && IsValidMessageType(message.MessageType)
                    && (!message.IsAiReply || message.MessageType == UserMessageType)
                    && message.ProtectedPayload is not null
                    && !(State.Status == ClosedStatus && message.SenderIsAgent):
                State = State with
                {
                    Status = State.Status == ClosedStatus ? OpenStatus : State.Status,
                    AgentId = message.SenderIsAgent && !message.IsAiReply && State.AgentId is null
                        ? message.SenderId
                        : State.AgentId,
                    UpdatedAt = message.OccurredOn,
                    AggregateVersion = message.AggregateVersion
                };
                return Result.Success();

            case ConversationMessagesReadEvent messagesRead
                when messagesRead.MessageIds.Count > 0 && messagesRead.MessageIds.All(id => id > 0):
                State = State with { AggregateVersion = messagesRead.AggregateVersion };
                return Result.Success();

            default:
                return InvalidHistory();
        }
    }

    private Result<IReadOnlyList<DomainEventBase>> LastEventResult() =>
        Result.Success<IReadOnlyList<DomainEventBase>>([_pendingEvents[^1]]);

    private static bool IsValidChatMode(string chatMode) => chatMode is HumanChatMode or AiChatMode;

    private static bool IsValidAiSelection(string chatMode, long? aiConfigId) =>
        chatMode == AiChatMode ? aiConfigId is > 0 : aiConfigId is null;

    private static bool IsValidMessageType(string messageType) =>
        messageType is SystemMessageType or UserMessageType;

    private static bool IsValidContactFields(IReadOnlyList<string> fields) =>
        fields.Count > 0 && fields.All(field => field is "email" or "phone" or "notes");

    private static bool IsValidMetadataFields(IReadOnlyList<string> fields) =>
        fields.Count > 0
        && fields.All(field => field is
            "website" or "referrer" or "browser" or "operating_system" or "language" or "ip_address" or "location"
            or "last_seen_at");

    private static string ContactFieldName(ConversationContactField field) => field switch
    {
        ConversationContactField.Email => "email",
        ConversationContactField.Phone => "phone",
        ConversationContactField.Notes => "notes",
        _ => string.Empty
    };

    private static string MetadataFieldName(ConversationMetadataField field) => field switch
    {
        ConversationMetadataField.Website => "website",
        ConversationMetadataField.Referrer => "referrer",
        ConversationMetadataField.Browser => "browser",
        ConversationMetadataField.OperatingSystem => "operating_system",
        ConversationMetadataField.Language => "language",
        ConversationMetadataField.IpAddress => "ip_address",
        ConversationMetadataField.Location => "location",
        ConversationMetadataField.LastSeenAt => "last_seen_at",
        _ => string.Empty
    };

    private static Result InvalidHistory() =>
        Result.Failure(Error.Failure(
            "conversation.history.invalid",
            "The conversation event history is inconsistent."));

    private static Result<T> InvalidHistory<T>() =>
        Result.Failure<T>(Error.Failure(
            "conversation.history.invalid",
            "The conversation event history is inconsistent."));
}
