using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiCs.Application.AiConfigurations;
using AiCs.Domain.AiConfigurations;
using AiCs.Domain.AiConfigurations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Security;
using Compendium.Core.Domain.Events;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class AiConfigurationProjectionApplier(
    IAggregateDataKeyStore keys,
    IEventPayloadProtector protector) : IRebuildableOrderedProjection
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string Name => "ai_configurations";

    public bool HandlesStream(string streamId) =>
        streamId.StartsWith("ai-configuration:", StringComparison.Ordinal)
        && long.TryParse(
            streamId.AsSpan("ai-configuration:".Length),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var id)
        && id > 0
        && streamId == AiConfigurationAggregate.StreamId(id);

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
        if (first is not AiConfigurationCreatedEvent
            || events.Any(domainEvent => Validate(domainEvent).ConfigurationId != first.ConfigurationId))
        {
            throw new InvalidOperationException("Invalid AI configuration history for rebuild.");
        }

        await using var command = new NpgsqlCommand(
            "DELETE FROM ai_configurations WHERE id = @id",
            connection,
            transaction);
        command.Parameters.AddWithValue("id", first.ConfigurationId);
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
        var configurationEvent = Validate(domainEvent);
        await using var command = new NpgsqlCommand
        {
            Connection = connection,
            Transaction = transaction
        };
        var parameters = command.Parameters;
        parameters.AddWithValue("id", configurationEvent.ConfigurationId);
        parameters.AddWithValue("version", configurationEvent.AggregateVersion);
        parameters.AddWithValue("time", configurationEvent.OccurredOn);

        switch (configurationEvent)
        {
            case AiConfigurationCreatedEvent created:
            {
                var payload = await DecodeAsync(
                        created,
                        AiConfigurationCreatedEvent.EventName,
                        created.ProtectedPayload,
                        cancellationToken)
                    .ConfigureAwait(false);
                command.CommandText = """
                    INSERT INTO ai_configurations (
                        id, user_id, provider, api_url, model, model_type, is_active, is_public,
                        description, created_at, updated_at, aggregate_version)
                    VALUES (
                        @id, @userId, @provider, @apiUrl, @model, @modelType, @isActive, @isPublic,
                        @description, @time, @time, @version)
                    """;
                parameters.AddWithValue("userId", created.OwnerUserId);
                AddPublicFields(parameters, payload);
                break;
            }

            case AiConfigurationUpdatedEvent updated:
            {
                var payload = await DecodeAsync(
                        updated,
                        AiConfigurationUpdatedEvent.EventName,
                        updated.ProtectedPayload,
                        cancellationToken)
                    .ConfigureAwait(false);
                command.CommandText = """
                    UPDATE ai_configurations SET
                        provider = @provider,
                        api_url = @apiUrl,
                        model = @model,
                        model_type = @modelType,
                        is_active = @isActive,
                        is_public = @isPublic,
                        description = @description,
                        updated_at = @time,
                        aggregate_version = @version
                    WHERE id = @id
                    """;
                AddPublicFields(parameters, payload);
                break;
            }

            case AiConfigurationOwnershipTransferredEvent transferred:
                command.CommandText = """
                    UPDATE ai_configurations
                    SET user_id = @newOwner, updated_at = @time, aggregate_version = @version
                    WHERE id = @id AND user_id = @previousOwner
                    """;
                parameters.AddWithValue("newOwner", transferred.NewOwnerUserId);
                parameters.AddWithValue("previousOwner", transferred.PreviousOwnerUserId);
                break;

            case AiConfigurationDeletedEvent:
                command.CommandText = "DELETE FROM ai_configurations WHERE id = @id";
                break;

            default:
                throw new InvalidOperationException("Unsupported AI configuration event.");
        }

        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Expected one AI configuration projection row.");
        }
    }

    private async Task<AiConfigurationPayload> DecodeAsync(
        AiConfigurationDomainEvent domainEvent,
        string eventType,
        ProtectedPayload protectedPayload,
        CancellationToken cancellationToken)
    {
        var id = domainEvent.ConfigurationId.ToString(CultureInfo.InvariantCulture);
        var key = await keys.GetAsync(AiConfigurationAggregate.AggregateType, id, cancellationToken)
            .ConfigureAwait(false);
        if (key.IsFailure)
        {
            throw new InvalidOperationException(key.Error.Message);
        }

        try
        {
            var plaintext = protector.Unprotect(
                AiConfigurationAggregate.AggregateType,
                id,
                eventType,
                domainEvent.AggregateVersion,
                domainEvent.EventId,
                protectedPayload,
                key.Value);
            if (plaintext.IsFailure)
            {
                throw new InvalidOperationException(plaintext.Error.Message);
            }

            try
            {
                var payload = JsonSerializer.Deserialize<AiConfigurationPayload>(plaintext.Value, JsonOptions);
                return payload is not null
                    && payload.Provider is not null
                    && payload.ApiUrl is not null
                    && payload.ApiKey is not null
                    && payload.Model is not null
                    && payload.ModelType is not null
                    && payload.Description is not null
                    ? payload
                    : throw new InvalidOperationException("Invalid AI configuration event payload.");
            }
            catch (JsonException exception)
            {
                throw new InvalidOperationException("Invalid AI configuration event payload.", exception);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext.Value);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key.Value);
        }
    }

    private static AiConfigurationDomainEvent Validate(IDomainEvent value)
    {
        const string streamPrefix = "ai-configuration:";
        if (value is not AiConfigurationDomainEvent configurationEvent
            || !configurationEvent.AggregateId.StartsWith(streamPrefix, StringComparison.Ordinal)
            || !long.TryParse(
                configurationEvent.AggregateId.AsSpan(streamPrefix.Length),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var id)
            || configurationEvent.AggregateId != AiConfigurationAggregate.StreamId(id)
            || configurationEvent.AggregateType != AiConfigurationAggregate.AggregateType
            || configurationEvent.ConfigurationId != id
            || configurationEvent.EventVersion != 1
            || configurationEvent.AggregateVersion <= 0
            || configurationEvent.EventId == Guid.Empty)
        {
            throw new InvalidOperationException("Invalid AI configuration stream or event.");
        }

        return configurationEvent;
    }

    private static void AddPublicFields(NpgsqlParameterCollection parameters, AiConfigurationPayload payload)
    {
        parameters.AddWithValue("provider", payload.Provider);
        parameters.AddWithValue("apiUrl", payload.ApiUrl);
        parameters.AddWithValue("model", payload.Model);
        parameters.AddWithValue("modelType", payload.ModelType);
        parameters.AddWithValue("isActive", payload.IsActive);
        parameters.AddWithValue("isPublic", payload.IsPublic);
        parameters.AddWithValue("description", payload.Description);
    }
}
