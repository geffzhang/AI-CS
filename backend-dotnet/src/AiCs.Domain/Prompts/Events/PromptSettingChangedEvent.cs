using Compendium.Core.Domain.Events;
using System.Text.Json.Serialization;

namespace AiCs.Domain.Prompts.Events;

public sealed class PromptSettingChangedEvent : DomainEventBase
{
    public const string EventName = "prompt_setting.changed";

    public PromptSettingChangedEvent(
        Guid eventId,
        string key,
        string content,
        long aggregateVersion,
        DateTimeOffset occurredOn)
        : base(
            eventId,
            PromptSettingsAggregate.StreamId,
            PromptSettingsAggregate.AggregateType,
            occurredOn,
            aggregateVersion,
            1)
    {
        Key = key;
        Content = content;
    }

    [JsonConstructor]
    public PromptSettingChangedEvent(
        Guid eventId,
        string aggregateId,
        string aggregateType,
        DateTimeOffset occurredOn,
        long aggregateVersion,
        int eventVersion,
        string key,
        string content)
        : base(eventId, aggregateId, aggregateType, occurredOn, aggregateVersion, eventVersion)
    {
        Key = key;
        Content = content;
    }

    public string Key { get; }

    public string Content { get; }
}
