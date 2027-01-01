using Compendium.Core.Domain.Events;
using System.Text.Json.Serialization;

namespace AiCs.Domain.KnowledgeBases.Events;

public abstract class KnowledgeBaseDomainEvent : DomainEventBase
{
    protected KnowledgeBaseDomainEvent(
        Guid eventId,
        long knowledgeBaseId,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(
            eventId,
            KnowledgeBaseAggregate.StreamId(knowledgeBaseId),
            KnowledgeBaseAggregate.AggregateType,
            occurredOn,
            aggregateVersion,
            1)
    {
        KnowledgeBaseId = knowledgeBaseId;
    }

    protected KnowledgeBaseDomainEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long knowledgeBaseId)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
    {
        KnowledgeBaseId = knowledgeBaseId;
    }

    public long KnowledgeBaseId { get; }
}

public sealed class KnowledgeBaseCreatedEvent : KnowledgeBaseDomainEvent
{
    public const string EventName = "knowledge_base.created";

    public KnowledgeBaseCreatedEvent(
        Guid eventId,
        long knowledgeBaseId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        string name,
        string description,
        bool ragEnabled)
        : base(eventId, knowledgeBaseId, aggregateVersion, occurredOn)
    {
        Name = name;
        Description = description;
        RagEnabled = ragEnabled;
    }

    [JsonConstructor]
    public KnowledgeBaseCreatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long knowledgeBaseId,
        string name,
        string description,
        bool ragEnabled)
        : base(
            eventId,
            aggregateId,
            aggregateType,
            occurredOn,
            aggregateVersion,
            eventVersion,
            knowledgeBaseId)
    {
        Name = name;
        Description = description;
        RagEnabled = ragEnabled;
    }

    public string Name { get; }

    public string Description { get; }

    public bool RagEnabled { get; }
}

public sealed class KnowledgeBaseUpdatedEvent : KnowledgeBaseDomainEvent
{
    public const string EventName = "knowledge_base.updated";

    public KnowledgeBaseUpdatedEvent(
        Guid eventId,
        long knowledgeBaseId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        string name,
        string description,
        bool ragEnabled)
        : base(eventId, knowledgeBaseId, aggregateVersion, occurredOn)
    {
        Name = name;
        Description = description;
        RagEnabled = ragEnabled;
    }

    [JsonConstructor]
    public KnowledgeBaseUpdatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long knowledgeBaseId,
        string name,
        string description,
        bool ragEnabled)
        : base(
            eventId,
            aggregateId,
            aggregateType,
            occurredOn,
            aggregateVersion,
            eventVersion,
            knowledgeBaseId)
    {
        Name = name;
        Description = description;
        RagEnabled = ragEnabled;
    }

    public string Name { get; }

    public string Description { get; }

    public bool RagEnabled { get; }
}

public sealed class KnowledgeBaseDeletedEvent : KnowledgeBaseDomainEvent
{
    public const string EventName = "knowledge_base.deleted";

    public KnowledgeBaseDeletedEvent(
        Guid eventId,
        long knowledgeBaseId,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(eventId, knowledgeBaseId, aggregateVersion, occurredOn)
    {
    }

    [JsonConstructor]
    public KnowledgeBaseDeletedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long knowledgeBaseId)
        : base(
            eventId,
            aggregateId,
            aggregateType,
            occurredOn,
            aggregateVersion,
            eventVersion,
            knowledgeBaseId)
    {
    }
}
