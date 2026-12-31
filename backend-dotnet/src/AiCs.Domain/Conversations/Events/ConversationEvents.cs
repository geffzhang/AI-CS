using AiCs.Domain.Users.Events;
using Compendium.Core.Domain.Events;
using System.Text.Json.Serialization;

namespace AiCs.Domain.Conversations.Events;

public abstract class ConversationDomainEvent : DomainEventBase
{
    protected ConversationDomainEvent(
        Guid eventId,
        long conversationId,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(
            eventId,
            ConversationAggregate.StreamId(conversationId),
            ConversationAggregate.AggregateType,
            occurredOn,
            aggregateVersion,
            1)
    {
        ConversationId = conversationId;
    }

    protected ConversationDomainEvent(
        long conversationId,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(
            Guid.NewGuid(),
            ConversationAggregate.StreamId(conversationId),
            ConversationAggregate.AggregateType,
            occurredOn,
            aggregateVersion,
            1)
    {
        ConversationId = conversationId;
    }

    protected ConversationDomainEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
    {
        ConversationId = conversationId;
    }

    public long ConversationId { get; }
}

public sealed class ConversationCreatedEvent : ConversationDomainEvent
{
    public const string EventName = "conversation.created";

    public ConversationCreatedEvent(
        Guid eventId,
        long conversationId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        string chatMode,
        ProtectedPayload protectedPayload,
        long? aiConfigId = null)
        : base(eventId, conversationId, aggregateVersion, occurredOn)
    {
        ChatMode = chatMode;
        ProtectedPayload = protectedPayload;
        AiConfigId = aiConfigId;
    }

    [JsonConstructor]
    public ConversationCreatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId,
        string chatMode,
        ProtectedPayload protectedPayload,
        long? aiConfigId = null)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, conversationId)
    {
        ChatMode = chatMode;
        ProtectedPayload = protectedPayload;
        AiConfigId = aiConfigId;
    }

    public string ChatMode { get; }

    public ProtectedPayload ProtectedPayload { get; }

    public long? AiConfigId { get; }
}

public sealed class ConversationMetadataUpdatedEvent : ConversationDomainEvent
{
    public const string EventName = "conversation.metadata_updated";

    public ConversationMetadataUpdatedEvent(
        Guid eventId,
        long conversationId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        IReadOnlyList<string> updatedFields,
        ProtectedPayload protectedPayload)
        : base(eventId, conversationId, aggregateVersion, occurredOn)
    {
        UpdatedFields = updatedFields.ToArray();
        ProtectedPayload = protectedPayload;
    }

    [JsonConstructor]
    public ConversationMetadataUpdatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId,
        IReadOnlyList<string> updatedFields,
        ProtectedPayload protectedPayload)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, conversationId)
    {
        UpdatedFields = updatedFields.ToArray();
        ProtectedPayload = protectedPayload;
    }

    public IReadOnlyList<string> UpdatedFields { get; }

    public ProtectedPayload ProtectedPayload { get; }
}

public sealed class ConversationContactUpdatedEvent : ConversationDomainEvent
{
    public const string EventName = "conversation.contact_updated";

    public ConversationContactUpdatedEvent(
        Guid eventId,
        long conversationId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        IReadOnlyList<string> updatedFields,
        ProtectedPayload protectedPayload)
        : base(eventId, conversationId, aggregateVersion, occurredOn)
    {
        UpdatedFields = updatedFields.ToArray();
        ProtectedPayload = protectedPayload;
    }

    [JsonConstructor]
    public ConversationContactUpdatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId,
        IReadOnlyList<string> updatedFields,
        ProtectedPayload protectedPayload)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, conversationId)
    {
        UpdatedFields = updatedFields.ToArray();
        ProtectedPayload = protectedPayload;
    }

    public IReadOnlyList<string> UpdatedFields { get; }

    public ProtectedPayload ProtectedPayload { get; }
}

public sealed class ConversationClosedEvent : ConversationDomainEvent
{
    public const string EventName = "conversation.closed";

    public ConversationClosedEvent(long conversationId, long aggregateVersion, DateTimeOffset occurredOn)
        : base(conversationId, aggregateVersion, occurredOn)
    {
    }

    [JsonConstructor]
    public ConversationClosedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, conversationId)
    {
    }
}

public sealed class ConversationMessageCreatedEvent : ConversationDomainEvent
{
    public const string EventName = "conversation.message_created";

    public ConversationMessageCreatedEvent(
        Guid eventId,
        long conversationId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        long senderId,
        bool senderIsAgent,
        string messageType,
        ProtectedPayload protectedPayload,
        bool isAiReply = false)
        : base(eventId, conversationId, aggregateVersion, occurredOn)
    {
        SenderId = senderId;
        SenderIsAgent = senderIsAgent;
        MessageType = messageType;
        ProtectedPayload = protectedPayload;
        IsAiReply = isAiReply;
    }

    [JsonConstructor]
    public ConversationMessageCreatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId,
        long senderId,
        bool senderIsAgent,
        string messageType,
        ProtectedPayload protectedPayload,
        bool isAiReply = false)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, conversationId)
    {
        SenderId = senderId;
        SenderIsAgent = senderIsAgent;
        MessageType = messageType;
        ProtectedPayload = protectedPayload;
        IsAiReply = isAiReply;
    }

    public long SenderId { get; }

    public bool SenderIsAgent { get; }

    public string MessageType { get; }

    public ProtectedPayload ProtectedPayload { get; }

    public bool IsAiReply { get; }
}

public sealed class ConversationMessagesReadEvent : ConversationDomainEvent
{
    public const string EventName = "conversation.messages_read";

    public ConversationMessagesReadEvent(
        long conversationId,
        long aggregateVersion,
        DateTimeOffset readAt,
        IReadOnlyList<long> messageIds,
        bool readerIsAgent)
        : base(conversationId, aggregateVersion, readAt)
    {
        MessageIds = messageIds.ToArray();
        ReaderIsAgent = readerIsAgent;
    }

    [JsonConstructor]
    public ConversationMessagesReadEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId,
        IReadOnlyList<long> messageIds,
        bool readerIsAgent)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, conversationId)
    {
        MessageIds = messageIds.ToArray();
        ReaderIsAgent = readerIsAgent;
    }

    public IReadOnlyList<long> MessageIds { get; }

    public bool ReaderIsAgent { get; }
}

public sealed class ConversationModeChangedEvent : ConversationDomainEvent
{
    public const string EventName = "conversation.mode_changed";

    public ConversationModeChangedEvent(
        Guid eventId,
        long conversationId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        string chatMode,
        long? aiConfigId)
        : base(eventId, conversationId, aggregateVersion, occurredOn)
    {
        ChatMode = chatMode;
        AiConfigId = aiConfigId;
    }

    [JsonConstructor]
    public ConversationModeChangedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long conversationId,
        string chatMode,
        long? aiConfigId)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, conversationId)
    {
        ChatMode = chatMode;
        AiConfigId = aiConfigId;
    }

    public string ChatMode { get; }

    public long? AiConfigId { get; }
}
