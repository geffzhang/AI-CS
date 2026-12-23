using Compendium.Core.Domain.Events;

namespace AiCs.Domain.Users.Events;

public sealed class UserPasswordChangedEvent : DomainEventBase
{
    public const string EventName = "user.password-changed";

    public UserPasswordChangedEvent(
        long userId,
        long userVersion,
        long aggregateVersion,
        DateTimeOffset occurredOn,
        ProtectedPayload protectedPayload)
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
        ProtectedPayload = protectedPayload;
    }

    [System.Text.Json.Serialization.JsonConstructor]
    public UserPasswordChangedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        long userId,
        long userVersion,
        ProtectedPayload protectedPayload)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
    {
        UserId = userId;
        UserVersion = userVersion;
        ProtectedPayload = protectedPayload;
    }

    public long UserId { get; }

    public long UserVersion { get; }

    public ProtectedPayload ProtectedPayload { get; }
}
