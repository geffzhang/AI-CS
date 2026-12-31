using AiCs.Domain.AiConfigurations.Events;
using AiCs.Domain.Users.Events;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;

namespace AiCs.Domain.AiConfigurations;

public sealed class AiConfigurationAggregate
{
    public const string AggregateType = "ai_configuration";

    private readonly List<DomainEventBase> _pendingEvents = [];

    private AiConfigurationAggregate(long id)
    {
        Id = id;
    }

    public static string StreamId(long id) => $"ai-configuration:{id}";

    public long Id { get; }

    public long OwnerUserId { get; private set; }

    public long AggregateVersion { get; private set; }

    public bool IsDeleted { get; private set; }

    public IReadOnlyList<DomainEventBase> PendingEvents => _pendingEvents;

    public static Result<AiConfigurationAggregate> Create(
        long id,
        long ownerUserId,
        Guid eventId,
        DateTimeOffset occurredOn,
        ProtectedPayload protectedPayload)
    {
        if (id <= 0 || ownerUserId <= 0)
        {
            return Result.Failure<AiConfigurationAggregate>(Error.Validation(
                "ai_configuration.create.id_invalid",
                "Positive configuration and owner IDs are required."));
        }

        if (eventId == Guid.Empty || protectedPayload is null)
        {
            return Result.Failure<AiConfigurationAggregate>(Error.Validation(
                "ai_configuration.create.payload_invalid",
                "A non-empty event ID and protected payload are required."));
        }

        var aggregate = new AiConfigurationAggregate(id);
        aggregate.AddEvent(new AiConfigurationCreatedEvent(
            eventId,
            id,
            ownerUserId,
            1,
            occurredOn,
            protectedPayload));
        return Result.Success(aggregate);
    }

    public static Result<AiConfigurationAggregate> Restore(
        long id,
        IEnumerable<DomainEventBase> events)
    {
        if (id <= 0 || events is null)
        {
            return InvalidHistory<AiConfigurationAggregate>();
        }

        var history = events.ToArray();
        if (history.Length == 0 || history[0] is not AiConfigurationCreatedEvent)
        {
            return InvalidHistory<AiConfigurationAggregate>();
        }

        var aggregate = new AiConfigurationAggregate(id);
        foreach (var domainEvent in history)
        {
            var applyResult = aggregate.Apply(domainEvent);
            if (applyResult.IsFailure)
            {
                return Result.Failure<AiConfigurationAggregate>(applyResult.Error);
            }
        }

        return Result.Success(aggregate);
    }

    public Result<IReadOnlyList<DomainEventBase>> Update(
        Guid eventId,
        DateTimeOffset occurredOn,
        ProtectedPayload protectedPayload)
    {
        if (IsDeleted)
        {
            return InvalidTransition("ai_configuration.update.deleted", "A deleted configuration cannot be updated.");
        }

        if (eventId == Guid.Empty || protectedPayload is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "ai_configuration.update.payload_invalid",
                "A non-empty event ID and protected payload are required."));
        }

        AddEvent(new AiConfigurationUpdatedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn,
            protectedPayload));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> Delete(Guid eventId, DateTimeOffset occurredOn)
    {
        if (IsDeleted)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "ai_configuration.delete.event_id_invalid",
                "A non-empty deletion event ID is required."));
        }

        AddEvent(new AiConfigurationDeletedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn));
        return LastEventResult();
    }

    public Result<IReadOnlyList<DomainEventBase>> TransferOwnership(
        long newOwnerUserId,
        Guid eventId,
        DateTimeOffset occurredOn)
    {
        if (IsDeleted)
        {
            return InvalidTransition(
                "ai_configuration.transfer.deleted",
                "A deleted configuration cannot be transferred.");
        }

        if (newOwnerUserId <= 0)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "ai_configuration.transfer.owner_invalid",
                "A positive new owner ID is required."));
        }

        if (newOwnerUserId == OwnerUserId)
        {
            return Result.Success<IReadOnlyList<DomainEventBase>>([]);
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "ai_configuration.transfer.event_id_invalid",
                "A non-empty ownership event ID is required."));
        }

        AddEvent(new AiConfigurationOwnershipTransferredEvent(
            eventId,
            Id,
            OwnerUserId,
            newOwnerUserId,
            checked(AggregateVersion + 1),
            occurredOn));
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
        if (domainEvent is not AiConfigurationDomainEvent configurationEvent
            || configurationEvent.ConfigurationId != Id
            || configurationEvent.AggregateId != StreamId(Id)
            || configurationEvent.AggregateType != AggregateType
            || configurationEvent.EventId == Guid.Empty
            || configurationEvent.EventVersion != 1
            || configurationEvent.AggregateVersion != checked(AggregateVersion + 1))
        {
            return InvalidHistory();
        }

        if (AggregateVersion == 0 && configurationEvent is not AiConfigurationCreatedEvent
            || AggregateVersion > 0 && configurationEvent is AiConfigurationCreatedEvent)
        {
            return InvalidHistory();
        }

        switch (configurationEvent)
        {
            case AiConfigurationCreatedEvent created
                when created.OwnerUserId > 0
                    && created.ProtectedPayload is not null
                    && AggregateVersion == 0:
                OwnerUserId = created.OwnerUserId;
                AggregateVersion = created.AggregateVersion;
                return Result.Success();

            case AiConfigurationUpdatedEvent updated
                when !IsDeleted && updated.ProtectedPayload is not null:
                AggregateVersion = updated.AggregateVersion;
                return Result.Success();

            case AiConfigurationOwnershipTransferredEvent transferred
                when !IsDeleted
                    && transferred.PreviousOwnerUserId == OwnerUserId
                    && transferred.NewOwnerUserId > 0
                    && transferred.NewOwnerUserId != OwnerUserId:
                OwnerUserId = transferred.NewOwnerUserId;
                AggregateVersion = transferred.AggregateVersion;
                return Result.Success();

            case AiConfigurationDeletedEvent when !IsDeleted:
                IsDeleted = true;
                AggregateVersion = configurationEvent.AggregateVersion;
                return Result.Success();

            default:
                return InvalidHistory();
        }
    }

    private Result<IReadOnlyList<DomainEventBase>> LastEventResult() =>
        Result.Success<IReadOnlyList<DomainEventBase>>([_pendingEvents[^1]]);

    private static Result<IReadOnlyList<DomainEventBase>> InvalidTransition(string code, string message) =>
        Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(code, message));

    private static Result InvalidHistory() =>
        Result.Failure(Error.Failure(
            "ai_configuration.history.invalid",
            "The AI configuration event history is inconsistent."));

    private static Result<T> InvalidHistory<T>() =>
        Result.Failure<T>(Error.Failure(
            "ai_configuration.history.invalid",
            "The AI configuration event history is inconsistent."));
}
