using AiCs.Application.Prompts;
using AiCs.Domain.Prompts;
using AiCs.Domain.Prompts.Events;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;

namespace AiCs.Infrastructure.Persistence;

public sealed class PromptSettingsEventRepository(
    IEventStore eventStore,
    ProjectionBarrier projectionBarrier) : IPromptSettingsEventRepository
{
    public async Task<Result<PromptSettingsAggregate>> LoadAsync(CancellationToken cancellationToken)
    {
        var version = await eventStore.GetVersionAsync(PromptSettingsAggregate.StreamId, cancellationToken)
            .ConfigureAwait(false);
        if (version.IsFailure)
        {
            return Result.Failure<PromptSettingsAggregate>(version.Error);
        }

        if (version.Value == 0)
        {
            return Result.Success(PromptSettingsAggregate.Create());
        }

        var events = await eventStore.GetEventsInRangeAsync(
                PromptSettingsAggregate.StreamId,
                1,
                version.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (events.IsFailure)
        {
            return Result.Failure<PromptSettingsAggregate>(events.Error);
        }

        if (events.Value.Count != version.Value)
        {
            return InvalidHistory();
        }

        for (var index = 0; index < events.Value.Count; index++)
        {
            if (events.Value[index] is not PromptSettingChangedEvent changed
                || changed.AggregateId != PromptSettingsAggregate.StreamId
                || changed.AggregateType != PromptSettingsAggregate.AggregateType
                || changed.EventVersion != 1
                || changed.AggregateVersion != index + 1L
                || changed.EventId == Guid.Empty)
            {
                return InvalidHistory();
            }
        }

        var restored = PromptSettingsAggregate.Restore(events.Value.Cast<DomainEventBase>());
        return restored.IsSuccess
            ? restored
            : Result.Failure<PromptSettingsAggregate>(restored.Error);
    }

    public async Task<Result> AppendAsync(
        PromptSettingsAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (expectedVersion < 0
            || aggregate.PendingEvents.Count != 1
            || aggregate.AggregateVersion != checked(expectedVersion + 1)
            || aggregate.PendingEvents[0] is not PromptSettingChangedEvent changed
            || changed.AggregateId != PromptSettingsAggregate.StreamId
            || changed.AggregateType != PromptSettingsAggregate.AggregateType
            || changed.AggregateVersion != checked(expectedVersion + 1))
        {
            return Result.Failure(Error.Validation(
                "prompt_setting.event_store.invalid_append",
                "A prompt setting command must append one event at the next stream version."));
        }

        var append = await eventStore.AppendEventsAsync(
                PromptSettingsAggregate.StreamId,
                [changed],
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsSuccess)
        {
            return Result.Success();
        }

        var occupied = await eventStore.GetEventsInRangeAsync(
                PromptSettingsAggregate.StreamId,
                checked(expectedVersion + 1),
                checked(expectedVersion + 1),
                cancellationToken)
            .ConfigureAwait(false);
        if (occupied.IsSuccess && occupied.Value.Count == 1)
        {
            return occupied.Value[0].EventId == changed.EventId
                ? Result.Success()
                : AppendConflict();
        }

        var currentVersion = await eventStore.GetVersionAsync(
                PromptSettingsAggregate.StreamId,
                cancellationToken)
            .ConfigureAwait(false);
        return currentVersion.IsSuccess && currentVersion.Value == expectedVersion
            ? AppendConflict()
            : Result.Failure(Error.Failure(
                "prompt_setting.event_store.outcome_unknown",
                "The prompt setting event append result could not be confirmed."));
    }

    public Task<Result> WaitForProjectionAsync(long version, CancellationToken cancellationToken) =>
        projectionBarrier.WaitAsync(PromptSettingsAggregate.StreamId, version, cancellationToken);

    private static Result<PromptSettingsAggregate> InvalidHistory() =>
        Result.Failure<PromptSettingsAggregate>(Error.Failure(
            "prompt_setting.history.invalid",
            "The prompt settings event history is inconsistent."));

    private static Result AppendConflict() =>
        Result.Failure(Error.Failure(
            "prompt_setting.event_store.conflict",
            "Prompt settings changed before the event could be appended."));
}
