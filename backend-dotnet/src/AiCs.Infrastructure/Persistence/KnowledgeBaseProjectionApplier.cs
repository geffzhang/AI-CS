using System.Globalization;
using AiCs.Domain.KnowledgeBases;
using AiCs.Domain.KnowledgeBases.Events;
using Compendium.Core.Domain.Events;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class KnowledgeBaseProjectionApplier : IRebuildableOrderedProjection
{
    public string Name => "knowledge_bases";

    public bool HandlesStream(string streamId) =>
        streamId.StartsWith("knowledge-base:", StringComparison.Ordinal)
        && long.TryParse(
            streamId.AsSpan("knowledge-base:".Length),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var id)
        && id > 0
        && streamId == KnowledgeBaseAggregate.StreamId(id);

    public bool RequiresTombstoneAwareRebuild(IReadOnlyList<IDomainEvent> events) => false;

    public async Task ResetAsync(
        IReadOnlyList<IDomainEvent> events,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (events.Count == 0)
        {
            return;
        }

        var first = Validate(events[0]);
        if (first is not KnowledgeBaseCreatedEvent)
        {
            throw new InvalidOperationException("Invalid knowledge base event history for rebuild.");
        }

        var history = new DomainEventBase[events.Count];
        for (var index = 0; index < events.Count; index++)
        {
            var knowledgeBaseEvent = index == 0 ? first : Validate(events[index]);
            if (knowledgeBaseEvent.KnowledgeBaseId != first.KnowledgeBaseId
                || knowledgeBaseEvent.AggregateVersion != index + 1L
                || (index > 0 && knowledgeBaseEvent is KnowledgeBaseCreatedEvent))
            {
                throw new InvalidOperationException("Invalid knowledge base event history for rebuild.");
            }

            history[index] = knowledgeBaseEvent;
        }

        var restored = KnowledgeBaseAggregate.Restore(first.KnowledgeBaseId, history);
        if (restored.IsFailure)
        {
            throw new InvalidOperationException("Invalid knowledge base event history for rebuild.");
        }

        await using var command = new NpgsqlCommand(
            "DELETE FROM knowledge_bases WHERE id = @id",
            connection,
            transaction);
        command.Parameters.AddWithValue("id", first.KnowledgeBaseId);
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
        var knowledgeBaseEvent = Validate(domainEvent);
        await using var command = new NpgsqlCommand
        {
            Connection = connection,
            Transaction = transaction
        };
        var parameters = command.Parameters;
        parameters.AddWithValue("id", knowledgeBaseEvent.KnowledgeBaseId);
        parameters.AddWithValue("version", knowledgeBaseEvent.AggregateVersion);

        switch (knowledgeBaseEvent)
        {
            case KnowledgeBaseCreatedEvent created:
                command.CommandText = """
                    INSERT INTO knowledge_bases (
                        id, name, description, document_count, rag_enabled, created_at, updated_at,
                        aggregate_version)
                    VALUES (@id, @name, @description, 0, @ragEnabled, @time, @time, @version)
                    """;
                parameters.AddWithValue("name", created.Name);
                parameters.AddWithValue("description", created.Description);
                parameters.AddWithValue("ragEnabled", created.RagEnabled);
                parameters.AddWithValue("time", created.OccurredOn);
                break;

            case KnowledgeBaseUpdatedEvent updated:
                command.CommandText = """
                    UPDATE knowledge_bases
                    SET name = @name, description = @description, rag_enabled = @ragEnabled,
                        updated_at = @time, aggregate_version = @version
                    WHERE id = @id
                    """;
                parameters.AddWithValue("name", updated.Name);
                parameters.AddWithValue("description", updated.Description);
                parameters.AddWithValue("ragEnabled", updated.RagEnabled);
                parameters.AddWithValue("time", updated.OccurredOn);
                break;

            case KnowledgeBaseDeletedEvent:
                command.CommandText = "DELETE FROM knowledge_bases WHERE id = @id";
                break;

            default:
                throw new InvalidOperationException("Unsupported knowledge base event.");
        }

        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Expected one knowledge base projection row.");
        }
    }

    private KnowledgeBaseDomainEvent Validate(IDomainEvent value)
    {
        if (value is not KnowledgeBaseDomainEvent knowledgeBaseEvent
            || !HandlesStream(knowledgeBaseEvent.AggregateId)
            || knowledgeBaseEvent.AggregateId != KnowledgeBaseAggregate.StreamId(knowledgeBaseEvent.KnowledgeBaseId)
            || knowledgeBaseEvent.AggregateType != KnowledgeBaseAggregate.AggregateType
            || knowledgeBaseEvent.EventVersion != 1
            || knowledgeBaseEvent.AggregateVersion <= 0
            || knowledgeBaseEvent.EventId == Guid.Empty)
        {
            throw new InvalidOperationException("Invalid knowledge base stream or event.");
        }

        if (knowledgeBaseEvent switch
            {
                KnowledgeBaseCreatedEvent created =>
                    created.AggregateVersion == 1
                    && !string.IsNullOrEmpty(created.Name)
                    && created.Description is not null,
                KnowledgeBaseUpdatedEvent updated =>
                    updated.AggregateVersion > 1
                    && !string.IsNullOrEmpty(updated.Name)
                    && updated.Description is not null,
                KnowledgeBaseDeletedEvent => knowledgeBaseEvent.AggregateVersion > 1,
                _ => false
            } is false)
        {
            throw new InvalidOperationException("Invalid knowledge base event.");
        }

        return knowledgeBaseEvent;
    }
}
