using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiCs.Application.AiConfigurations;
using AiCs.Domain.AiConfigurations;
using AiCs.Domain.AiConfigurations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Security;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class AiConfigurationEventRepository(
    IEventStore eventStore,
    NpgsqlDataSource dataSource,
    IAggregateDataKeyStore keyStore,
    IEventPayloadProtector payloadProtector,
    ProjectionBarrier projectionBarrier) : IAiConfigurationEventRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<Result<long>> NextIdAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand("SELECT nextval('ai_configuration_id_seq')", connection);
            var id = Convert.ToInt64(
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
            return id > 0
                ? Result.Success(id)
                : Result.Failure<long>(Error.Failure(
                    "ai_configuration.id.invalid",
                    "The configuration ID sequence returned an invalid ID."));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<long>(Error.Failure(
                "ai_configuration.id.unavailable",
                "A configuration ID could not be allocated."));
        }
    }

    public async Task<Result<AiConfigurationSnapshot>> LoadAsync(
        long id,
        CancellationToken cancellationToken)
    {
        if (id <= 0)
        {
            return NotFound<AiConfigurationSnapshot>();
        }

        var streamId = AiConfigurationAggregate.StreamId(id);
        var version = await eventStore.GetVersionAsync(streamId, cancellationToken).ConfigureAwait(false);
        if (version.IsFailure)
        {
            return Result.Failure<AiConfigurationSnapshot>(version.Error);
        }

        if (version.Value == 0)
        {
            return NotFound<AiConfigurationSnapshot>();
        }

        var eventsResult = await eventStore.GetEventsInRangeAsync(
                streamId,
                1,
                version.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (eventsResult.IsFailure)
        {
            return Result.Failure<AiConfigurationSnapshot>(eventsResult.Error);
        }

        var events = new AiConfigurationDomainEvent[eventsResult.Value.Count];
        for (var index = 0; index < events.Length; index++)
        {
            if (eventsResult.Value[index] is not AiConfigurationDomainEvent domainEvent
                || !IsValidEvent(domainEvent, id, index + 1L))
            {
                return InvalidHistory<AiConfigurationSnapshot>();
            }

            events[index] = domainEvent;
        }

        if (events.Length != version.Value || events[0] is not AiConfigurationCreatedEvent)
        {
            return InvalidHistory<AiConfigurationSnapshot>();
        }

        var restored = AiConfigurationAggregate.Restore(
            id,
            events.Cast<DomainEventBase>());
        if (restored.IsFailure)
        {
            return Result.Failure<AiConfigurationSnapshot>(restored.Error);
        }

        var keyResult = await keyStore.GetAsync(
                AiConfigurationAggregate.AggregateType,
                FormatId(id),
                cancellationToken)
            .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<AiConfigurationSnapshot>(keyResult.Error);
        }

        var dataKey = keyResult.Value;
        try
        {
            AiConfigurationPayload? latestPayload = null;
            foreach (var domainEvent in events)
            {
                var protectedPayload = GetProtectedPayload(domainEvent);
                if (protectedPayload is null)
                {
                    continue;
                }

                var decoded = DecodePayload(domainEvent, protectedPayload, dataKey);
                if (decoded.IsFailure)
                {
                    return Result.Failure<AiConfigurationSnapshot>(decoded.Error);
                }

                latestPayload = decoded.Value;
            }

            return latestPayload is null
                ? InvalidHistory<AiConfigurationSnapshot>()
                : Result.Success(new AiConfigurationSnapshot(restored.Value, latestPayload));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public async Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long id,
        Guid eventId,
        long aggregateVersion,
        string eventType,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken)
    {
        var creating = eventType == AiConfigurationCreatedEvent.EventName;
        if (id <= 0
            || eventId == Guid.Empty
            || aggregateVersion <= 0
            || (creating && aggregateVersion != 1)
            || (!creating && eventType != AiConfigurationUpdatedEvent.EventName)
            || (!creating && aggregateVersion == 1)
            || plaintext.IsEmpty)
        {
            return Result.Failure<ProtectedPayload>(Error.Validation(
                "ai_configuration.payload.invalid_context",
                "A positive configuration ID and version, event ID, supported event type, and payload are required."));
        }

        var keyResult = creating
            ? await keyStore.CreateAsync(
                    AiConfigurationAggregate.AggregateType,
                    FormatId(id),
                    cancellationToken)
                .ConfigureAwait(false)
            : await keyStore.GetAsync(
                    AiConfigurationAggregate.AggregateType,
                    FormatId(id),
                    cancellationToken)
                .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<ProtectedPayload>(keyResult.Error);
        }

        var dataKey = keyResult.Value;
        try
        {
            return Result.Success(payloadProtector.Protect(
                AiConfigurationAggregate.AggregateType,
                FormatId(id),
                eventType,
                aggregateVersion,
                eventId,
                plaintext.Span,
                dataKey));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            if (creating)
            {
                var cleanup = await DestroyDataKeyAsync(id, CancellationToken.None).ConfigureAwait(false);
                if (cleanup.IsFailure)
                {
                    return Result.Failure<ProtectedPayload>(cleanup.Error);
                }
            }

            return Result.Failure<ProtectedPayload>(Error.Failure(
                "ai_configuration.payload.protect_failed",
                "The AI configuration event payload could not be protected."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public async Task<Result> AppendAsync(
        AiConfigurationAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (aggregate.Id <= 0
            || expectedVersion < 0
            || aggregate.PendingEvents.Count != 1
            || aggregate.AggregateVersion != checked(expectedVersion + 1))
        {
            return InvalidAppend();
        }

        var pendingEvent = aggregate.PendingEvents[0];
        var streamId = AiConfigurationAggregate.StreamId(aggregate.Id);
        if (pendingEvent is not AiConfigurationDomainEvent configurationEvent
            || configurationEvent.AggregateId != streamId
            || configurationEvent.AggregateType != AiConfigurationAggregate.AggregateType
            || configurationEvent.ConfigurationId != aggregate.Id
            || configurationEvent.AggregateVersion != checked(expectedVersion + 1))
        {
            return InvalidAppend();
        }

        var append = await eventStore.AppendEventsAsync(
                streamId,
                [pendingEvent],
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
            return occupied.Value[0].EventId == pendingEvent.EventId
                ? Result.Success()
                : AppendConflict();
        }

        var currentVersion = await eventStore.GetVersionAsync(streamId, cancellationToken)
            .ConfigureAwait(false);
        if (currentVersion.IsSuccess && currentVersion.Value == expectedVersion)
        {
            if (expectedVersion == 0)
            {
                var cleanup = await DestroyDataKeyAsync(aggregate.Id, CancellationToken.None)
                    .ConfigureAwait(false);
                if (cleanup.IsFailure)
                {
                    return cleanup;
                }
            }

            return AppendConflict();
        }

        return Result.Failure(Error.Failure(
            "ai_configuration.event_store.outcome_unknown",
            "The AI configuration event append result could not be confirmed."));
    }

    public Task<Result> WaitForProjectionAsync(
        string streamId,
        long version,
        CancellationToken cancellationToken) =>
        projectionBarrier.WaitAsync(streamId, version, cancellationToken);

    private Result<AiConfigurationPayload> DecodePayload(
        AiConfigurationDomainEvent domainEvent,
        ProtectedPayload protectedPayload,
        byte[] dataKey)
    {
        var eventType = GetEventType(domainEvent);
        if (eventType is null)
        {
            return InvalidHistory<AiConfigurationPayload>();
        }

        var plaintext = payloadProtector.Unprotect(
            AiConfigurationAggregate.AggregateType,
            FormatId(domainEvent.ConfigurationId),
            eventType,
            domainEvent.AggregateVersion,
            domainEvent.EventId,
            protectedPayload,
            dataKey);
        if (plaintext.IsFailure)
        {
            return Result.Failure<AiConfigurationPayload>(plaintext.Error);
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
                ? Result.Success(payload)
                : InvalidHistory<AiConfigurationPayload>();
        }
        catch (JsonException)
        {
            return InvalidHistory<AiConfigurationPayload>();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext.Value);
        }
    }

    private async Task<Result> DestroyDataKeyAsync(long id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var destroyed = await keyStore.DestroyAsync(
                AiConfigurationAggregate.AggregateType,
                FormatId(id),
                transaction,
                cancellationToken)
            .ConfigureAwait(false);
        if (destroyed.IsFailure)
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            return Result.Failure(destroyed.Error);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Result.Success();
    }

    private static ProtectedPayload? GetProtectedPayload(AiConfigurationDomainEvent domainEvent) =>
        domainEvent switch
        {
            AiConfigurationCreatedEvent created => created.ProtectedPayload,
            AiConfigurationUpdatedEvent updated => updated.ProtectedPayload,
            _ => null
        };

    private static string? GetEventType(AiConfigurationDomainEvent domainEvent) =>
        domainEvent switch
        {
            AiConfigurationCreatedEvent => AiConfigurationCreatedEvent.EventName,
            AiConfigurationUpdatedEvent => AiConfigurationUpdatedEvent.EventName,
            _ => null
        };

    private static bool IsValidEvent(AiConfigurationDomainEvent domainEvent, long id, long version) =>
        domainEvent.ConfigurationId == id
        && domainEvent.AggregateId == AiConfigurationAggregate.StreamId(id)
        && domainEvent.AggregateType == AiConfigurationAggregate.AggregateType
        && domainEvent.EventId != Guid.Empty
        && domainEvent.AggregateVersion == version
        && domainEvent.EventVersion == 1
        && (domainEvent switch
        {
            AiConfigurationCreatedEvent created => version == 1 && created.OwnerUserId > 0,
            AiConfigurationUpdatedEvent updated => version > 1 && updated.ProtectedPayload is not null,
            AiConfigurationOwnershipTransferredEvent transferred =>
                version > 1 && transferred.PreviousOwnerUserId > 0 && transferred.NewOwnerUserId > 0,
            AiConfigurationDeletedEvent => version > 1,
            _ => false
        });

    private static string FormatId(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static Result InvalidAppend() =>
        Result.Failure(Error.Validation(
            "ai_configuration.event_store.invalid_append",
            "A configuration command must append exactly one event at the next stream version."));

    private static Result AppendConflict() =>
        Result.Failure(Error.Failure(
            "ai_configuration.event_store.conflict",
            "The AI configuration changed before the event could be appended."));

    private static Result<T> NotFound<T>() =>
        Result.Failure<T>(Error.Failure(
            "ai_configuration.not_found",
            "The AI configuration does not exist."));

    private static Result<T> InvalidHistory<T>() =>
        Result.Failure<T>(Error.Failure(
            "ai_configuration.history.invalid",
            "The AI configuration event history is inconsistent."));
}
