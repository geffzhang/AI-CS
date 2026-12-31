using AiCs.Domain.Users.Events;
using Compendium.Core.Domain.Events;
using System.Text.Json.Serialization;

namespace AiCs.Domain.AiConfigurations.Events;

public abstract class AiConfigurationDomainEvent : DomainEventBase
{
    protected AiConfigurationDomainEvent(
        Guid eventId,
        long configurationId,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(
            eventId,
            AiConfigurationAggregate.StreamId(configurationId),
            AiConfigurationAggregate.AggregateType,
            occurredOn,
            aggregateVersion,
            1)
    {
        ConfigurationId = configurationId;
    }

    protected AiConfigurationDomainEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long configurationId)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
    {
        ConfigurationId = configurationId;
    }

    public long ConfigurationId { get; }
}

public sealed class AiConfigurationCreatedEvent : AiConfigurationDomainEvent
{
    public const string EventName = "ai_configuration.created";

    public AiConfigurationCreatedEvent(
        Guid eventId,
        long configurationId,
        long ownerUserId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        ProtectedPayload protectedPayload)
        : base(eventId, configurationId, aggregateVersion, occurredOn)
    {
        OwnerUserId = ownerUserId;
        ProtectedPayload = protectedPayload;
    }

    [JsonConstructor]
    public AiConfigurationCreatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long configurationId,
        long ownerUserId,
        ProtectedPayload protectedPayload)
        : base(
            eventId,
            aggregateId,
            aggregateType,
            occurredOn,
            aggregateVersion,
            eventVersion,
            configurationId)
    {
        OwnerUserId = ownerUserId;
        ProtectedPayload = protectedPayload;
    }

    public long OwnerUserId { get; }

    public ProtectedPayload ProtectedPayload { get; }
}

public sealed class AiConfigurationUpdatedEvent : AiConfigurationDomainEvent
{
    public const string EventName = "ai_configuration.updated";

    public AiConfigurationUpdatedEvent(
        Guid eventId,
        long configurationId,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        ProtectedPayload protectedPayload)
        : base(eventId, configurationId, aggregateVersion, occurredOn)
    {
        ProtectedPayload = protectedPayload;
    }

    [JsonConstructor]
    public AiConfigurationUpdatedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long configurationId,
        ProtectedPayload protectedPayload)
        : base(
            eventId,
            aggregateId,
            aggregateType,
            occurredOn,
            aggregateVersion,
            eventVersion,
            configurationId)
    {
        ProtectedPayload = protectedPayload;
    }

    public ProtectedPayload ProtectedPayload { get; }
}

public sealed class AiConfigurationDeletedEvent : AiConfigurationDomainEvent
{
    public const string EventName = "ai_configuration.deleted";

    public AiConfigurationDeletedEvent(
        Guid eventId,
        long configurationId,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(eventId, configurationId, aggregateVersion, occurredOn)
    {
    }

    [JsonConstructor]
    public AiConfigurationDeletedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long configurationId)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, configurationId)
    {
    }
}

public sealed class AiConfigurationOwnershipTransferredEvent : AiConfigurationDomainEvent
{
    public const string EventName = "ai_configuration.ownership_transferred";

    public AiConfigurationOwnershipTransferredEvent(
        Guid eventId,
        long configurationId,
        long previousOwnerUserId,
        long newOwnerUserId,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(eventId, configurationId, aggregateVersion, occurredOn)
    {
        PreviousOwnerUserId = previousOwnerUserId;
        NewOwnerUserId = newOwnerUserId;
    }

    [JsonConstructor]
    public AiConfigurationOwnershipTransferredEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long configurationId,
        long previousOwnerUserId,
        long newOwnerUserId)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion, configurationId)
    {
        PreviousOwnerUserId = previousOwnerUserId;
        NewOwnerUserId = newOwnerUserId;
    }

    public long PreviousOwnerUserId { get; }

    public long NewOwnerUserId { get; }
}
