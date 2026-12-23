using Compendium.Core.Domain.Events;

namespace AiCs.Domain.Users.Events;

public sealed class UserErasedEvent : DomainEventBase
{
    public const string EventName = "user.erased";

    public UserErasedEvent(
        long userId,
        long userVersion,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(
            Guid.NewGuid(),
            UserAggregate.IdentityStreamId,
            UserAggregate.AggregateType,
            occurredOn,
            aggregateVersion,
            1)
    {
        UserId = userId;
        UserVersion = userVersion;
    }

    [System.Text.Json.Serialization.JsonConstructor]
    public UserErasedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long userId,
        long userVersion)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
    {
        UserId = userId;
        UserVersion = userVersion;
    }

    public long UserId { get; }

    public long UserVersion { get; }
}
