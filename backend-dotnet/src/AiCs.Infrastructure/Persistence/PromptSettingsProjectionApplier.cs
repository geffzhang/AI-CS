using AiCs.Domain.Prompts;
using AiCs.Domain.Prompts.Events;
using Compendium.Core.Domain.Events;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class PromptSettingsProjectionApplier : IRebuildableOrderedProjection
{
    public string Name => "prompt_settings";

    public bool HandlesStream(string streamId) => streamId == PromptSettingsAggregate.StreamId;

    public bool RequiresTombstoneAwareRebuild(IReadOnlyList<IDomainEvent> events) => false;

    public async Task ResetAsync(
        IReadOnlyList<IDomainEvent> events,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (events.Any(value => Validate(value).AggregateVersion <= 0))
        {
            throw new InvalidOperationException("Invalid prompt settings history for rebuild.");
        }

        await using var command = new NpgsqlCommand("DELETE FROM prompt_settings", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public void CompleteRebuild()
    {
    }

    public async Task ApplyAsync(
        IDomainEvent domainEvent,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        var changed = Validate(domainEvent);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO prompt_settings (key, content, updated_at, aggregate_version)
            VALUES (@key, @content, @time, @version)
            ON CONFLICT (key) DO UPDATE SET
                content = EXCLUDED.content,
                updated_at = EXCLUDED.updated_at,
                aggregate_version = EXCLUDED.aggregate_version
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("key", changed.Key);
        command.Parameters.AddWithValue("content", changed.Content);
        command.Parameters.AddWithValue("time", changed.OccurredOn);
        command.Parameters.AddWithValue("version", changed.AggregateVersion);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Expected one prompt settings projection row.");
        }
    }

    private static PromptSettingChangedEvent Validate(IDomainEvent value)
    {
        if (value is not PromptSettingChangedEvent changed
            || changed.AggregateId != PromptSettingsAggregate.StreamId
            || changed.AggregateType != PromptSettingsAggregate.AggregateType
            || changed.EventVersion != 1
            || changed.AggregateVersion <= 0
            || changed.EventId == Guid.Empty
            || changed.Key is not ("no_kb_prompt" or "ai_fail_reply")
            || changed.Content is null)
        {
            throw new InvalidOperationException("Invalid prompt settings stream or event.");
        }

        return changed;
    }
}
