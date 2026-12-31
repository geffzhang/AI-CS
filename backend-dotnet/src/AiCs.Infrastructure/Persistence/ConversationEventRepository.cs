using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AiCs.Application.Conversations;
using AiCs.Domain.Conversations;
using AiCs.Domain.Conversations.Events;
using AiCs.Domain.Users.Events;
using AiCs.Infrastructure.Security;
using Compendium.Abstractions.EventSourcing;
using Compendium.Core.Domain.Events;
using Compendium.Core.Results;
using Npgsql;

namespace AiCs.Infrastructure.Persistence;

public sealed class ConversationEventRepository(
    IEventStore eventStore,
    NpgsqlDataSource dataSource,
    IAggregateDataKeyStore keyStore,
    IEventPayloadProtector payloadProtector,
    ProjectionBarrier projectionBarrier) : IConversationEventRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<Result<ConversationAggregate>> LoadAsync(
        long conversationId,
        CancellationToken cancellationToken)
    {
        var historyResult = await ReadHistoryAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (historyResult.IsFailure)
        {
            return Result.Failure<ConversationAggregate>(historyResult.Error);
        }

        var keyResult = await keyStore.GetAsync(
                ConversationAggregate.AggregateType,
                FormatId(conversationId),
                cancellationToken)
            .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<ConversationAggregate>(keyResult.Error);
        }

        var dataKey = keyResult.Value;
        try
        {
            foreach (var domainEvent in historyResult.Value)
            {
                var payload = GetProtectedPayload(domainEvent);
                if (payload is null)
                {
                    continue;
                }

                var plaintext = Unprotect(domainEvent, payload, dataKey);
                if (plaintext.IsFailure)
                {
                    return Result.Failure<ConversationAggregate>(plaintext.Error);
                }

                CryptographicOperations.ZeroMemory(plaintext.Value);
            }

            var restored = ConversationAggregate.Restore(
                conversationId,
                historyResult.Value.Cast<DomainEventBase>());
            return restored.IsSuccess
                ? restored
                : Result.Failure<ConversationAggregate>(restored.Error);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public async Task<Result<bool>> HasAiReplyAsync(
        long conversationId,
        long sourceMessageId,
        CancellationToken cancellationToken)
    {
        if (conversationId <= 0 || sourceMessageId <= 0)
        {
            return Result.Failure<bool>(Error.Validation(
                "conversation.ai_reply.lookup_invalid",
                "Positive conversation and source message IDs are required."));
        }

        var historyResult = await ReadHistoryAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (historyResult.IsFailure)
        {
            return Result.Failure<bool>(historyResult.Error);
        }

        var restored = ConversationAggregate.Restore(
            conversationId,
            historyResult.Value.Cast<DomainEventBase>());
        if (restored.IsFailure)
        {
            return Result.Failure<bool>(restored.Error);
        }

        var replies = historyResult.Value
            .OfType<ConversationMessageCreatedEvent>()
            .Where(message => message.IsAiReply)
            .ToArray();
        if (replies.Length == 0)
        {
            return Result.Success(false);
        }

        var keyResult = await keyStore.GetAsync(
            ConversationAggregate.AggregateType,
            FormatId(conversationId),
            cancellationToken).ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<bool>(keyResult.Error);
        }

        var dataKey = keyResult.Value;
        try
        {
            foreach (var reply in replies)
            {
                var plaintext = Unprotect(reply, reply.ProtectedPayload, dataKey);
                if (plaintext.IsFailure)
                {
                    return Result.Failure<bool>(plaintext.Error);
                }

                try
                {
                    var payload = JsonSerializer.Deserialize<MessageCreatedPayload>(
                        plaintext.Value,
                        JsonOptions);
                    if (payload is null || payload.MessageId <= 0 || payload.ReplyToMessageId is not > 0)
                    {
                        return Result.Failure<bool>(InvalidHistoryError());
                    }

                    if (payload.ReplyToMessageId == sourceMessageId)
                    {
                        return Result.Success(true);
                    }
                }
                catch (JsonException)
                {
                    return Result.Failure<bool>(InvalidHistoryError());
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext.Value);
                }
            }

            return Result.Success(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public async Task<Result> AppendAsync(
        ConversationAggregate aggregate,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (aggregate.Id <= 0 || expectedVersion < 0)
        {
            return InvalidAppend();
        }

        var pendingEvents = aggregate.PendingEvents.Cast<IDomainEvent>().ToArray();
        if (pendingEvents.Length == 0)
        {
            return aggregate.AggregateVersion == expectedVersion
                ? Result.Success()
                : InvalidAppend();
        }

        if (!ValidatePendingEvents(aggregate, pendingEvents, expectedVersion))
        {
            return InvalidAppend();
        }

        var streamId = ConversationAggregate.StreamId(aggregate.Id);
        var append = await AppendWhileHoldingStreamLockAsync(
                aggregate.Id,
                streamId,
                pendingEvents,
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return append;
        }

        return await WaitForProjectionAsync(
                streamId,
                aggregate.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result> AppendWhileHoldingStreamLockAsync(
        long conversationId,
        string streamId,
        IReadOnlyList<IDomainEvent> pendingEvents,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        await using var lockConnection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        var lockAcquired = false;
        try
        {
            await AcquireConversationAppendLockAsync(lockConnection, streamId, cancellationToken)
                .ConfigureAwait(false);
            lockAcquired = true;

            var keyResult = await keyStore.GetAsync(
                    ConversationAggregate.AggregateType,
                    FormatId(conversationId),
                    cancellationToken)
                .ConfigureAwait(false);
            if (keyResult.IsFailure)
            {
                return Result.Failure(keyResult.Error);
            }

            var dataKey = keyResult.Value;
            try
            {
                foreach (var domainEvent in pendingEvents)
                {
                    var conversationEvent = (ConversationDomainEvent)domainEvent;
                    var payload = GetProtectedPayload(conversationEvent);
                    if (payload is null)
                    {
                        continue;
                    }

                    var plaintext = Unprotect(conversationEvent, payload, dataKey);
                    if (plaintext.IsFailure)
                    {
                        return Result.Failure(plaintext.Error);
                    }

                    CryptographicOperations.ZeroMemory(plaintext.Value);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(dataKey);
            }

            var append = await eventStore.AppendEventsAsync(
                    streamId,
                    pendingEvents,
                    expectedVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            return append.IsFailure
                ? await HandleAppendFailureAsync(
                        conversationId,
                        pendingEvents,
                        expectedVersion,
                        append.Error,
                        cancellationToken)
                    .ConfigureAwait(false)
                : Result.Success();
        }
        finally
        {
            if (lockAcquired)
            {
                await ReleaseConversationAppendLockAsync(lockConnection, streamId)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async Task AcquireConversationAppendLockAsync(
        NpgsqlConnection connection,
        string streamId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_lock(hashtextextended(@streamId, 0))",
            connection);
        command.Parameters.AddWithValue("streamId", streamId);
        await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReleaseConversationAppendLockAsync(
        NpgsqlConnection connection,
        string streamId)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_unlock(hashtextextended(@streamId, 0))",
            connection);
        command.Parameters.AddWithValue("streamId", streamId);
        var released = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
        if (released is not true)
        {
            throw new InvalidOperationException("The conversation append lock was not held by this session.");
        }
    }

    public async Task<Result<string>> ReadVisitorAccessTokenAsync(
        long conversationId,
        CancellationToken cancellationToken)
    {
        var historyResult = await ReadHistoryAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (historyResult.IsFailure)
        {
            return Result.Failure<string>(historyResult.Error);
        }

        if (historyResult.Value[0] is not ConversationCreatedEvent created)
        {
            return Result.Failure<string>(InvalidHistoryError());
        }

        var keyResult = await keyStore.GetAsync(
                ConversationAggregate.AggregateType,
                FormatId(conversationId),
                cancellationToken)
            .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<string>(keyResult.Error);
        }

        var dataKey = keyResult.Value;
        try
        {
            var plaintext = Unprotect(created, created.ProtectedPayload, dataKey);
            if (plaintext.IsFailure)
            {
                return Result.Failure<string>(plaintext.Error);
            }

            try
            {
                var payload = JsonSerializer.Deserialize<ConversationCreatedPayload>(
                    plaintext.Value,
                    JsonOptions);
                if (payload?.AccessToken is null)
                {
                    return Result.Failure<string>(Error.Failure(
                        "conversation.access_token.missing",
                        "The protected conversation creation event does not contain an access token."));
                }

                return Result.Success(payload.AccessToken);
            }
            catch (JsonException)
            {
                return Result.Failure<string>(Error.Failure(
                    "conversation.access_token.invalid",
                    "The protected conversation creation payload could not be read."));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext.Value);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public async Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long conversationId,
        Guid eventId,
        long aggregateVersion,
        string eventType,
        ReadOnlyMemory<byte> plaintext,
        CancellationToken cancellationToken)
    {
        if (conversationId <= 0
            || eventId == Guid.Empty
            || aggregateVersion <= 0
            || !IsProtectedEventType(eventType)
            || (eventType == ConversationCreatedEvent.EventName && aggregateVersion != 1)
            || (eventType != ConversationCreatedEvent.EventName && aggregateVersion == 1))
        {
            return Result.Failure<ProtectedPayload>(Error.Validation(
                "conversation.payload.invalid_context",
                "A positive conversation ID and version, event ID, and protected event type are required."));
        }

        var aggregateId = FormatId(conversationId);
        var keyResult = await GetOrCreateDataKeyAsync(
                aggregateId,
                eventType == ConversationCreatedEvent.EventName,
                cancellationToken)
            .ConfigureAwait(false);
        if (keyResult.IsFailure)
        {
            return Result.Failure<ProtectedPayload>(keyResult.Error);
        }

        var dataKey = keyResult.Value.DataKey;
        try
        {
            var protectedPayload = payloadProtector.Protect(
                ConversationAggregate.AggregateType,
                aggregateId,
                eventType,
                aggregateVersion,
                eventId,
                plaintext.Span,
                dataKey);
            return Result.Success(protectedPayload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            if (keyResult.Value.Created)
            {
                var cleanup = await CleanupCreatedDataKeyIfStreamEmptyAsync(
                        conversationId,
                        aggregateId,
                        CancellationToken.None)
                    .ConfigureAwait(false);
                if (cleanup.IsFailure)
                {
                    return Result.Failure<ProtectedPayload>(cleanup.Error);
                }
            }

            return Result.Failure<ProtectedPayload>(Error.Failure(
                "conversation.payload.protect_failed",
                "The conversation event payload could not be protected."));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public Task<Result> WaitForProjectionAsync(
        string streamId,
        long version,
        CancellationToken cancellationToken) =>
        projectionBarrier.WaitAsync(streamId, version, cancellationToken);

    private async Task<Result<IReadOnlyList<ConversationDomainEvent>>> ReadHistoryAsync(
        long conversationId,
        CancellationToken cancellationToken)
    {
        if (conversationId <= 0)
        {
            return Result.Failure<IReadOnlyList<ConversationDomainEvent>>(NotFoundError());
        }

        var streamId = ConversationAggregate.StreamId(conversationId);
        var versionResult = await eventStore.GetVersionAsync(streamId, cancellationToken).ConfigureAwait(false);
        if (versionResult.IsFailure)
        {
            return Result.Failure<IReadOnlyList<ConversationDomainEvent>>(versionResult.Error);
        }

        if (versionResult.Value == 0)
        {
            return Result.Failure<IReadOnlyList<ConversationDomainEvent>>(NotFoundError());
        }

        var eventsResult = await eventStore.GetEventsInRangeAsync(
                streamId,
                1,
                versionResult.Value,
                cancellationToken)
            .ConfigureAwait(false);
        if (eventsResult.IsFailure)
        {
            return Result.Failure<IReadOnlyList<ConversationDomainEvent>>(eventsResult.Error);
        }

        var events = eventsResult.Value.ToArray();
        if (events.Length != versionResult.Value)
        {
            return Result.Failure<IReadOnlyList<ConversationDomainEvent>>(InvalidHistoryError());
        }

        var conversationEvents = new ConversationDomainEvent[events.Length];
        for (var index = 0; index < events.Length; index++)
        {
            if (events[index] is not ConversationDomainEvent conversationEvent
                || !IsValidEvent(conversationEvent, conversationId, streamId, index + 1))
            {
                return Result.Failure<IReadOnlyList<ConversationDomainEvent>>(InvalidHistoryError());
            }

            conversationEvents[index] = conversationEvent;
        }

        if (conversationEvents[0] is not ConversationCreatedEvent
            || conversationEvents.Skip(1).Any(domainEvent => domainEvent is ConversationCreatedEvent))
        {
            return Result.Failure<IReadOnlyList<ConversationDomainEvent>>(InvalidHistoryError());
        }

        return Result.Success<IReadOnlyList<ConversationDomainEvent>>(conversationEvents);
    }

    private Result<byte[]> Unprotect(
        ConversationDomainEvent domainEvent,
        ProtectedPayload payload,
        byte[] dataKey)
    {
        var eventType = GetEventType(domainEvent);
        if (eventType is null)
        {
            return Result.Failure<byte[]>(InvalidHistoryError());
        }

        return payloadProtector.Unprotect(
            ConversationAggregate.AggregateType,
            FormatId(domainEvent.ConversationId),
            eventType,
            domainEvent.AggregateVersion,
            domainEvent.EventId,
            payload,
            dataKey);
    }

    private async Task<Result<(byte[] DataKey, bool Created)>> GetOrCreateDataKeyAsync(
        string aggregateId,
        bool allowCreate,
        CancellationToken cancellationToken)
    {
        var existing = await keyStore.GetAsync(
                ConversationAggregate.AggregateType,
                aggregateId,
                cancellationToken)
            .ConfigureAwait(false);
        if (existing.IsSuccess)
        {
            return Result.Success((existing.Value, false));
        }

        if (!string.Equals(existing.Error.Code, "aggregate_data_key.not_found", StringComparison.Ordinal))
        {
            return Result.Failure<(byte[] DataKey, bool Created)>(existing.Error);
        }

        if (!allowCreate)
        {
            return Result.Failure<(byte[] DataKey, bool Created)>(existing.Error);
        }

        var created = await keyStore.CreateAsync(
                ConversationAggregate.AggregateType,
                aggregateId,
                cancellationToken)
            .ConfigureAwait(false);
        if (created.IsSuccess)
        {
            return Result.Success((created.Value, true));
        }

        var raced = await keyStore.GetAsync(
                ConversationAggregate.AggregateType,
                aggregateId,
                cancellationToken)
            .ConfigureAwait(false);
        return raced.IsSuccess
            ? Result.Success((raced.Value, false))
            : Result.Failure<(byte[] DataKey, bool Created)>(created.Error);
    }

    private async Task<Result> HandleAppendFailureAsync(
        long conversationId,
        IReadOnlyList<IDomainEvent> pendingEvents,
        long expectedVersion,
        Error appendError,
        CancellationToken cancellationToken)
    {
        if (expectedVersion != 0
            || pendingEvents[0] is not ConversationCreatedEvent)
        {
            return Result.Failure(appendError);
        }

        var streamId = ConversationAggregate.StreamId(conversationId);
        var currentVersion = await eventStore.GetVersionAsync(streamId, cancellationToken)
            .ConfigureAwait(false);
        if (currentVersion.IsFailure)
        {
            return Result.Failure(appendError);
        }

        if (currentVersion.Value > 0)
        {
            return Result.Failure(appendError);
        }

        var cleanup = await CleanupUncommittedDataKeyAsync(
                FormatId(conversationId),
                cancellationToken)
            .ConfigureAwait(false);
        return cleanup.IsFailure
            ? Result.Failure(cleanup.Error)
            : Result.Failure(appendError);
    }

    private async Task<Result> CleanupCreatedDataKeyIfStreamEmptyAsync(
        long conversationId,
        string aggregateId,
        CancellationToken cancellationToken)
    {
        NpgsqlConnection lockConnection;
        try
        {
            lockConnection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return DataKeyCleanupFailure();
        }

        await using (lockConnection)
        {
            var streamId = ConversationAggregate.StreamId(conversationId);
            var lockAcquired = false;
            var cleanup = DataKeyCleanupFailure();
            try
            {
                try
                {
                    await AcquireConversationAppendLockAsync(
                            lockConnection,
                            streamId,
                            cancellationToken)
                        .ConfigureAwait(false);
                    lockAcquired = true;

                    var version = await eventStore.GetVersionAsync(streamId, cancellationToken)
                        .ConfigureAwait(false);
                    if (version.IsFailure)
                    {
                        cleanup = Result.Failure(version.Error);
                    }
                    else if (version.Value != 0)
                    {
                        cleanup = Result.Success();
                    }
                    else
                    {
                        cleanup = await CleanupUncommittedDataKeyAsync(aggregateId, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    cleanup = DataKeyCleanupFailure();
                }
            }
            finally
            {
                if (lockAcquired)
                {
                    try
                    {
                        await ReleaseConversationAppendLockAsync(lockConnection, streamId)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        cleanup = DataKeyCleanupFailure();
                    }
                }
            }

            return cleanup;
        }
    }

    private async Task<Result> CleanupUncommittedDataKeyAsync(
        string aggregateId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
                .ConfigureAwait(false);
            var destroy = await keyStore.DestroyAsync(
                    ConversationAggregate.AggregateType,
                    aggregateId,
                    transaction,
                    cancellationToken)
                .ConfigureAwait(false);
            if (destroy.IsFailure)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return Result.Failure(destroy.Error);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return DataKeyCleanupFailure();
        }
    }

    private static Result DataKeyCleanupFailure() =>
        Result.Failure(Error.Failure(
            "conversation.data_key.cleanup_failed",
            "The uncommitted conversation data key could not be removed."));

    private static bool ValidatePendingEvents(
        ConversationAggregate aggregate,
        IReadOnlyList<IDomainEvent> pendingEvents,
        long expectedVersion)
    {
        long finalVersion;
        try
        {
            finalVersion = checked(expectedVersion + pendingEvents.Count);
        }
        catch (OverflowException)
        {
            return false;
        }

        if (aggregate.AggregateVersion != finalVersion)
        {
            return false;
        }

        var streamId = ConversationAggregate.StreamId(aggregate.Id);
        for (var index = 0; index < pendingEvents.Count; index++)
        {
            var domainEvent = pendingEvents[index];
            var expectedEventVersion = expectedVersion + index + 1;
            if (domainEvent is not ConversationDomainEvent conversationEvent
                || !IsValidEvent(conversationEvent, aggregate.Id, streamId, expectedEventVersion)
                || GetEventType(conversationEvent) is null
                || (index == 0 && expectedVersion == 0 && conversationEvent is not ConversationCreatedEvent)
                || (expectedVersion > 0 && conversationEvent is ConversationCreatedEvent))
            {
                return false;
            }
        }

        return expectedVersion != 0 || pendingEvents[0] is ConversationCreatedEvent;
    }

    private static bool IsValidEvent(
        ConversationDomainEvent domainEvent,
        long conversationId,
        string streamId,
        long aggregateVersion) =>
        domainEvent.ConversationId == conversationId
        && string.Equals(domainEvent.AggregateId, streamId, StringComparison.Ordinal)
        && string.Equals(domainEvent.AggregateType, ConversationAggregate.AggregateType, StringComparison.Ordinal)
        && domainEvent.EventId != Guid.Empty
        && domainEvent.AggregateVersion == aggregateVersion
        && domainEvent.EventVersion == 1
        && GetEventType(domainEvent) is not null
        && (GetProtectedPayload(domainEvent) is not null
            || domainEvent is ConversationClosedEvent
                or ConversationMessagesReadEvent
                or ConversationModeChangedEvent);

    private static string? GetEventType(ConversationDomainEvent domainEvent) => domainEvent switch
    {
        ConversationCreatedEvent => ConversationCreatedEvent.EventName,
        ConversationMetadataUpdatedEvent => ConversationMetadataUpdatedEvent.EventName,
        ConversationContactUpdatedEvent => ConversationContactUpdatedEvent.EventName,
        ConversationClosedEvent => ConversationClosedEvent.EventName,
        ConversationMessageCreatedEvent => ConversationMessageCreatedEvent.EventName,
        ConversationMessagesReadEvent => ConversationMessagesReadEvent.EventName,
        ConversationModeChangedEvent => ConversationModeChangedEvent.EventName,
        _ => null
    };

    private static ProtectedPayload? GetProtectedPayload(ConversationDomainEvent domainEvent) => domainEvent switch
    {
        ConversationCreatedEvent created => created.ProtectedPayload,
        ConversationMetadataUpdatedEvent metadataUpdated => metadataUpdated.ProtectedPayload,
        ConversationContactUpdatedEvent contactUpdated => contactUpdated.ProtectedPayload,
        ConversationMessageCreatedEvent messageCreated => messageCreated.ProtectedPayload,
        _ => null
    };

    private static bool IsProtectedEventType(string eventType) =>
        eventType is ConversationCreatedEvent.EventName
            or ConversationMetadataUpdatedEvent.EventName
            or ConversationContactUpdatedEvent.EventName
            or ConversationMessageCreatedEvent.EventName;

    private static string FormatId(long conversationId) =>
        conversationId.ToString(CultureInfo.InvariantCulture);

    private static Error NotFoundError() =>
        Error.Failure("conversation.not_found", "The conversation was not found.");

    private static Error InvalidHistoryError() =>
        Error.Failure(
            "conversation.history.invalid",
            "The conversation event history is inconsistent.");

    private static Result InvalidAppend() =>
        Result.Failure(Error.Validation(
            "conversation.event_store.invalid_append",
            "The pending events do not match the expected conversation stream version."));
}
