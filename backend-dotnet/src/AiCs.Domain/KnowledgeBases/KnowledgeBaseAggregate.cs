using AiCs.Domain.KnowledgeBases.Events;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;

namespace AiCs.Domain.KnowledgeBases;

public sealed class KnowledgeBaseAggregate
{
    public const string AggregateType = "knowledge_base";

    private readonly List<DomainEventBase> _pendingEvents = [];

    private KnowledgeBaseAggregate(long id)
    {
        Id = id;
    }

    public static string StreamId(long id) => $"knowledge-base:{id}";

    public long Id { get; }

    public string Name { get; private set; } = string.Empty;

    public string Description { get; private set; } = string.Empty;

    public bool RagEnabled { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public long AggregateVersion { get; private set; }

    public bool IsDeleted { get; private set; }

    public IReadOnlyList<DomainEventBase> PendingEvents => _pendingEvents;

    public static Result<KnowledgeBaseAggregate> Create(
        long id,
        Guid eventId,
        DateTimeOffset occurredOn,
        string name,
        string description)
    {
        if (id <= 0 || string.IsNullOrEmpty(name) || eventId == Guid.Empty)
        {
            return Result.Failure<KnowledgeBaseAggregate>(Error.Validation(
                "knowledge_base.create.invalid",
                "A positive ID, non-empty event ID, and non-empty name are required."));
        }

        var aggregate = new KnowledgeBaseAggregate(id);
        aggregate.AddEvent(new KnowledgeBaseCreatedEvent(
            eventId,
            id,
            1,
            occurredOn,
            name,
            description,
            true));
        return Result.Success(aggregate);
    }

    public static Result<KnowledgeBaseAggregate> Restore(
        long id,
        IEnumerable<DomainEventBase> events)
    {
        if (id <= 0 || events is null)
        {
            return InvalidHistory<KnowledgeBaseAggregate>();
        }

        var history = events.ToArray();
        if (history.Length == 0 || history[0] is not KnowledgeBaseCreatedEvent)
        {
            return InvalidHistory<KnowledgeBaseAggregate>();
        }

        var aggregate = new KnowledgeBaseAggregate(id);
        foreach (var domainEvent in history)
        {
            var applyResult = aggregate.Apply(domainEvent);
            if (applyResult.IsFailure)
            {
                return Result.Failure<KnowledgeBaseAggregate>(applyResult.Error);
            }
        }

        return Result.Success(aggregate);
    }

    public Result<IReadOnlyList<DomainEventBase>> Update(
        Guid eventId,
        DateTimeOffset occurredOn,
        string name,
        string description,
        bool ragEnabled)
    {
        if (IsDeleted)
        {
            return InvalidTransition(
                "knowledge_base.update.deleted",
                "A deleted knowledge base cannot be updated.");
        }

        if (string.IsNullOrEmpty(name) || eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "knowledge_base.update.invalid",
                "A non-empty event ID and non-empty name are required."));
        }

        AddEvent(new KnowledgeBaseUpdatedEvent(
            eventId,
            Id,
            checked(AggregateVersion + 1),
            occurredOn,
            name,
            description,
            ragEnabled));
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
                "knowledge_base.delete.event_id_invalid",
                "A non-empty deletion event ID is required."));
        }

        AddEvent(new KnowledgeBaseDeletedEvent(
            eventId,
            Id,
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
        if (domainEvent is not KnowledgeBaseDomainEvent knowledgeBaseEvent
            || knowledgeBaseEvent.KnowledgeBaseId != Id
            || knowledgeBaseEvent.AggregateId != StreamId(Id)
            || knowledgeBaseEvent.AggregateType != AggregateType
            || knowledgeBaseEvent.EventId == Guid.Empty
            || knowledgeBaseEvent.EventVersion != 1
            || knowledgeBaseEvent.AggregateVersion != checked(AggregateVersion + 1))
        {
            return InvalidHistory();
        }

        if (AggregateVersion == 0 && knowledgeBaseEvent is not KnowledgeBaseCreatedEvent
            || AggregateVersion > 0 && knowledgeBaseEvent is KnowledgeBaseCreatedEvent)
        {
            return InvalidHistory();
        }

        switch (knowledgeBaseEvent)
        {
            case KnowledgeBaseCreatedEvent created
                when AggregateVersion == 0
                    && !string.IsNullOrEmpty(created.Name)
                    && created.Description is not null:
                Name = created.Name;
                Description = created.Description;
                RagEnabled = created.RagEnabled;
                CreatedAt = created.OccurredOn;
                UpdatedAt = created.OccurredOn;
                AggregateVersion = created.AggregateVersion;
                return Result.Success();

            case KnowledgeBaseUpdatedEvent updated
                when !IsDeleted
                    && !string.IsNullOrEmpty(updated.Name)
                    && updated.Description is not null:
                Name = updated.Name;
                Description = updated.Description;
                RagEnabled = updated.RagEnabled;
                UpdatedAt = updated.OccurredOn;
                AggregateVersion = updated.AggregateVersion;
                return Result.Success();

            case KnowledgeBaseDeletedEvent when !IsDeleted:
                IsDeleted = true;
                AggregateVersion = knowledgeBaseEvent.AggregateVersion;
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
            "knowledge_base.history.invalid",
            "The knowledge base event history is inconsistent."));

    private static Result<T> InvalidHistory<T>() =>
        Result.Failure<T>(Error.Failure(
            "knowledge_base.history.invalid",
            "The knowledge base event history is inconsistent."));
}
