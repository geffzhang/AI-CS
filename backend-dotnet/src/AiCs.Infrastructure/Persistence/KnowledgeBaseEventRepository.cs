using System.Globalization;
using AiCs.Application.KnowledgeBases;
using AiCs.Domain.KnowledgeBases;
using AiCs.Domain.KnowledgeBases.Events;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class KnowledgeBaseEventRepository(
    IEventStore eventStore,
    NpgsqlDataSource dataSource,
    ProjectionBarrier projectionBarrier) : IKnowledgeBaseEventRepository
{
    public async Task<Result<long>> NextIdAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(
                "SELECT nextval('knowledge_base_id_seq')",
                connection);
            var id = Convert.ToInt64(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            return id > 0
                ? Result.Success(id)
                : Result.Failure<long>(Error.Failure(
                    "knowledge_base.id.invalid",
                    "The knowledge base ID sequence returned an invalid ID."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<long>(Error.Failure(
                "knowledge_base.id.unavailable",
                "A knowledge base ID could not be allocated."));
        }
    }

    public async Task<Result<KnowledgeBaseAggregate>> LoadAsync(
        long id,
        CancellationToken cancellationToken)
    {
        if (id <= 0)
        {
            return NotFound();
        }

        var streamId = KnowledgeBaseAggregate.StreamId(id);
        var version = await eventStore.GetVersionAsync(streamId, cancellationToken).ConfigureAwait(false);
        if (version.IsFailure)
        {
            return Result.Failure<KnowledgeBaseAggregate>(version.Error);
        }

        if (version.Value == 0)
        {
            return NotFound();
        }

        var eventsResult = await eventStore.GetEventsInRangeAsync(
                streamId,
                1,
                version.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (eventsResult.IsFailure)
        {
            return Result.Failure<KnowledgeBaseAggregate>(eventsResult.Error);
        }

        if (eventsResult.Value.Count != version.Value)
        {
            return InvalidHistory();
        }

        var events = new DomainEventBase[eventsResult.Value.Count];
        for (var index = 0; index < events.Length; index++)
        {
            if (eventsResult.Value[index] is not KnowledgeBaseDomainEvent knowledgeBaseEvent
                || !IsValidEvent(knowledgeBaseEvent, id, index + 1L))
            {
                return InvalidHistory();
            }

            events[index] = knowledgeBaseEvent;
        }

        if (events[0] is not KnowledgeBaseCreatedEvent)
        {
            return InvalidHistory();
        }

        var restored = KnowledgeBaseAggregate.Restore(id, events);
        return restored.IsSuccess
            ? restored
            : Result.Failure<KnowledgeBaseAggregate>(restored.Error);
    }

    public async Task<Result> AppendAsync(
        KnowledgeBaseAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (aggregate.Id <= 0
            || expectedVersion < 0
            || aggregate.PendingEvents.Count != 1
            || aggregate.AggregateVersion != checked(expectedVersion + 1)
            || aggregate.PendingEvents[0] is not KnowledgeBaseDomainEvent knowledgeBaseEvent
            || !IsValidEvent(knowledgeBaseEvent, aggregate.Id, checked(expectedVersion + 1)))
        {
            return InvalidAppend();
        }

        var streamId = KnowledgeBaseAggregate.StreamId(aggregate.Id);
        var append = await eventStore.AppendEventsAsync(
                streamId,
                [knowledgeBaseEvent],
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsSuccess)
        {
            return Result.Success();
        }

        var occupied = await eventStore.GetEventsInRangeAsync(
                streamId,
                checked(expectedVersion + 1),
                checked(expectedVersion + 1),
                cancellationToken)
            .ConfigureAwait(false);
        if (occupied.IsSuccess && occupied.Value.Count == 1)
        {
            return occupied.Value[0].EventId == knowledgeBaseEvent.EventId
                ? Result.Success()
                : AppendConflict();
        }

        var currentVersion = await eventStore.GetVersionAsync(streamId, cancellationToken)
            .ConfigureAwait(false);
        return currentVersion.IsSuccess && currentVersion.Value == expectedVersion
            ? AppendConflict()
            : Result.Failure(Error.Failure(
                "knowledge_base.event_store.outcome_unknown",
                "The knowledge base event append result could not be confirmed."));
    }

    public Task<Result> WaitForProjectionAsync(
        string streamId,
        long version,
        CancellationToken cancellationToken) =>
        projectionBarrier.WaitAsync(streamId, version, cancellationToken);

    private static bool IsValidEvent(
        KnowledgeBaseDomainEvent domainEvent,
        long id,
        long version) =>
        domainEvent.KnowledgeBaseId == id
        && domainEvent.AggregateId == KnowledgeBaseAggregate.StreamId(id)
        && domainEvent.AggregateType == KnowledgeBaseAggregate.AggregateType
        && domainEvent.EventId != Guid.Empty
        && domainEvent.AggregateVersion == version
        && domainEvent.EventVersion == 1
        && (domainEvent switch
        {
            KnowledgeBaseCreatedEvent => version == 1,
            KnowledgeBaseUpdatedEvent => version > 1,
            KnowledgeBaseDeletedEvent => version > 1,
            _ => false
        });

    private static Result<KnowledgeBaseAggregate> NotFound() =>
        Result.Failure<KnowledgeBaseAggregate>(Error.Failure(
            "knowledge_base.not_found",
            "The knowledge base does not exist."));

    private static Result<KnowledgeBaseAggregate> InvalidHistory() =>
        Result.Failure<KnowledgeBaseAggregate>(Error.Failure(
            "knowledge_base.history.invalid",
            "The knowledge base event history is inconsistent."));

    private static Result InvalidAppend() =>
        Result.Failure(Error.Validation(
            "knowledge_base.event_store.invalid_append",
            "A knowledge base command must append one event at the next stream version."));

    private static Result AppendConflict() =>
        Result.Failure(Error.Failure(
            "knowledge_base.event_store.conflict",
            "The knowledge base changed before the event could be appended."));
}
