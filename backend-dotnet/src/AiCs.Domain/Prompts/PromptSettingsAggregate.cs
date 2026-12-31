using AiCs.Domain.Prompts.Events;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;

namespace AiCs.Domain.Prompts;

public sealed class PromptSettingsAggregate
{
    public const string StreamId = "prompts:global";
    public const string AggregateType = "prompt_settings";

    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly List<DomainEventBase> _pendingEvents = [];

    private PromptSettingsAggregate()
    {
    }

    public long AggregateVersion { get; private set; }

    public IReadOnlyDictionary<string, string> Values => _values;

    public IReadOnlyList<DomainEventBase> PendingEvents => _pendingEvents;

    public static PromptSettingsAggregate Create() => new();

    public static Result<PromptSettingsAggregate> Restore(IEnumerable<DomainEventBase> events)
    {
        if (events is null)
        {
            return InvalidHistory<PromptSettingsAggregate>();
        }

        var aggregate = new PromptSettingsAggregate();
        foreach (var domainEvent in events)
        {
            var applyResult = aggregate.Apply(domainEvent);
            if (applyResult.IsFailure)
            {
                return Result.Failure<PromptSettingsAggregate>(applyResult.Error);
            }
        }

        return Result.Success(aggregate);
    }

    public Result<IReadOnlyList<DomainEventBase>> Set(
        string key,
        string content,
        Guid eventId,
        DateTimeOffset occurredOn)
    {
        if (!IsAllowedKey(key) || content is null)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "prompt_setting.value_invalid",
                "Only the supported prompt keys and non-null content are accepted."));
        }

        if (eventId == Guid.Empty)
        {
            return Result.Failure<IReadOnlyList<DomainEventBase>>(Error.Validation(
                "prompt_setting.event_id_invalid",
                "A non-empty prompt event ID is required."));
        }

        AddEvent(new PromptSettingChangedEvent(
            eventId,
            key,
            content,
            checked(AggregateVersion + 1),
            occurredOn));
        return Result.Success<IReadOnlyList<DomainEventBase>>([_pendingEvents[^1]]);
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
        if (domainEvent is not PromptSettingChangedEvent changed
            || changed.EventId == Guid.Empty
            || changed.AggregateId != StreamId
            || changed.AggregateType != AggregateType
            || changed.EventVersion != 1
            || changed.AggregateVersion != checked(AggregateVersion + 1)
            || !IsAllowedKey(changed.Key)
            || changed.Content is null)
        {
            return InvalidHistory();
        }

        _values[changed.Key] = changed.Content;
        AggregateVersion = changed.AggregateVersion;
        return Result.Success();
    }

    private static bool IsAllowedKey(string key) => key is "no_kb_prompt" or "ai_fail_reply";

    private static Result InvalidHistory() =>
        Result.Failure(Error.Failure(
            "prompt_setting.history.invalid",
            "The prompt settings event history is inconsistent."));

    private static Result<T> InvalidHistory<T>() =>
        Result.Failure<T>(Error.Failure(
            "prompt_setting.history.invalid",
            "The prompt settings event history is inconsistent."));
}
