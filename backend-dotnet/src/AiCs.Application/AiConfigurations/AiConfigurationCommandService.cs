using System.Security.Cryptography;
using System.Text.Json;
using AiCs.Application.Users;
using AiCs.Domain.AiConfigurations;
using AiCs.Domain.AiConfigurations.Events;
using AiCs.Domain.Users.Events;
using Compendium.Core.Results;

namespace AiCs.Application.AiConfigurations;

public sealed class AiConfigurationCommandService(
    TimeProvider clock,
    IUserQueries users,
    IAiConfigurationQueries queries,
    IAiConfigurationEventRepository repository) : IAiConfigurationCommandService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<Result<AiConfigurationView>> CreateAsync(
        long actorUserId,
        long userId,
        AiConfigurationWrite request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (actorUserId <= 0 || userId <= 0)
        {
            return Invalid<AiConfigurationView>();
        }

        if (string.IsNullOrEmpty(request.ApiKey))
        {
            return Result.Failure<AiConfigurationView>(Error.Validation(
                "ai_configuration.api_key.required",
                "API Key cannot be empty."));
        }

        var owner = await users.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (owner.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(owner.Error);
        }

        var nextId = await repository.NextIdAsync(cancellationToken).ConfigureAwait(false);
        if (nextId.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(nextId.Error);
        }

        var payload = new AiConfigurationPayload(
            request.Provider ?? string.Empty,
            request.ApiUrl ?? string.Empty,
            request.ApiKey,
            request.Model ?? string.Empty,
            string.IsNullOrEmpty(request.ModelType) ? "text" : request.ModelType,
            true,
            request.IsPublic ?? false,
            request.Description ?? string.Empty);
        var eventId = Guid.NewGuid();
        var occurredOn = clock.GetUtcNow();
        var protectedPayload = await ProtectAsync(
                nextId.Value,
                eventId,
                1,
                AiConfigurationCreatedEvent.EventName,
                payload,
                cancellationToken)
            .ConfigureAwait(false);
        if (protectedPayload.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(protectedPayload.Error);
        }

        var aggregate = AiConfigurationAggregate.Create(
            nextId.Value,
            userId,
            eventId,
            occurredOn,
            protectedPayload.Value);
        if (aggregate.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(aggregate.Error);
        }

        var append = await repository.AppendAsync(aggregate.Value, 0, cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(append.Error);
        }

        var projection = await repository.WaitForProjectionAsync(
                AiConfigurationAggregate.StreamId(nextId.Value),
                aggregate.Value.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
        return projection.IsFailure
            ? Result.Failure<AiConfigurationView>(projection.Error)
            : await GetViewAsync(userId, nextId.Value, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<AiConfigurationView>> UpdateAsync(
        long actorUserId,
        long userId,
        long id,
        AiConfigurationWrite request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (actorUserId <= 0 || userId <= 0 || id <= 0)
        {
            return Invalid<AiConfigurationView>();
        }

        var loaded = await repository.LoadAsync(id, cancellationToken).ConfigureAwait(false);
        if (loaded.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(loaded.Error);
        }

        var snapshot = loaded.Value;
        if (snapshot.Aggregate.IsDeleted || snapshot.Aggregate.OwnerUserId != userId)
        {
            return NotFound<AiConfigurationView>();
        }

        if (request.ApiKey is not null && request.ApiKey.Length == 0)
        {
            return Result.Failure<AiConfigurationView>(Error.Validation(
                "ai_configuration.api_key.required",
                "API Key cannot be empty."));
        }

        if (request.Provider is null
            && request.ApiUrl is null
            && request.ApiKey is null
            && request.Model is null
            && request.ModelType is null
            && request.IsActive is null
            && request.IsPublic is null
            && request.Description is null)
        {
            return await GetViewAsync(userId, id, cancellationToken).ConfigureAwait(false);
        }

        var payload = snapshot.Payload with
        {
            Provider = request.Provider ?? snapshot.Payload.Provider,
            ApiUrl = request.ApiUrl ?? snapshot.Payload.ApiUrl,
            ApiKey = request.ApiKey ?? snapshot.Payload.ApiKey,
            Model = request.Model ?? snapshot.Payload.Model,
            ModelType = request.ModelType ?? snapshot.Payload.ModelType,
            IsActive = request.IsActive ?? snapshot.Payload.IsActive,
            IsPublic = request.IsPublic ?? snapshot.Payload.IsPublic,
            Description = request.Description ?? snapshot.Payload.Description
        };
        var expectedVersion = snapshot.Aggregate.AggregateVersion;
        var eventId = Guid.NewGuid();
        var eventVersion = checked(expectedVersion + 1);
        var protectedPayload = await ProtectAsync(
                id,
                eventId,
                eventVersion,
                AiConfigurationUpdatedEvent.EventName,
                payload,
                cancellationToken)
            .ConfigureAwait(false);
        if (protectedPayload.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(protectedPayload.Error);
        }

        var update = snapshot.Aggregate.Update(
            eventId,
            clock.GetUtcNow(),
            protectedPayload.Value);
        if (update.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(update.Error);
        }

        var append = await repository.AppendAsync(
                snapshot.Aggregate,
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(append.Error);
        }

        var projection = await repository.WaitForProjectionAsync(
                AiConfigurationAggregate.StreamId(id),
                snapshot.Aggregate.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
        return projection.IsFailure
            ? Result.Failure<AiConfigurationView>(projection.Error)
            : await GetViewAsync(userId, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result> DeleteAsync(
        long actorUserId,
        long userId,
        long id,
        CancellationToken cancellationToken)
    {
        if (actorUserId <= 0 || userId <= 0 || id <= 0)
        {
            return Invalid();
        }

        var current = await queries.FindAsync(userId, id, cancellationToken).ConfigureAwait(false);
        if (current.IsFailure)
        {
            return Result.Failure(current.Error);
        }

        if (current.Value is null)
        {
            return Result.Success();
        }

        var loaded = await repository.LoadAsync(id, cancellationToken).ConfigureAwait(false);
        if (loaded.IsFailure)
        {
            return Result.Failure(loaded.Error);
        }

        var expectedVersion = loaded.Value.Aggregate.AggregateVersion;
        var deleted = loaded.Value.Aggregate.Delete(Guid.NewGuid(), clock.GetUtcNow());
        if (deleted.IsFailure)
        {
            return Result.Failure(deleted.Error);
        }

        if (deleted.Value.Count == 0)
        {
            return Result.Success();
        }

        var append = await repository.AppendAsync(
                loaded.Value.Aggregate,
                expectedVersion,
                cancellationToken)
            .ConfigureAwait(false);
        if (append.IsFailure)
        {
            return append;
        }

        return await repository.WaitForProjectionAsync(
                AiConfigurationAggregate.StreamId(id),
                loaded.Value.Aggregate.AggregateVersion,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result<ProtectedPayload>> ProtectAsync(
        long id,
        Guid eventId,
        long aggregateVersion,
        string eventType,
        AiConfigurationPayload payload,
        CancellationToken cancellationToken)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        try
        {
            return await repository.ProtectPayloadAsync(
                    id,
                    eventId,
                    aggregateVersion,
                    eventType,
                    plaintext,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async Task<Result<AiConfigurationView>> GetViewAsync(
        long userId,
        long id,
        CancellationToken cancellationToken)
    {
        var result = await queries.FindAsync(userId, id, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure)
        {
            return Result.Failure<AiConfigurationView>(result.Error);
        }

        return result.Value is null
            ? NotFound<AiConfigurationView>()
            : Result.Success(result.Value);
    }

    private static Result Invalid() =>
        Result.Failure(Error.Validation(
            "ai_configuration.request.invalid",
            "Positive actor, owner, and configuration IDs are required."));

    private static Result<T> Invalid<T>() =>
        Result.Failure<T>(Error.Validation(
            "ai_configuration.request.invalid",
            "Positive actor, owner, and configuration IDs are required."));

    private static Result<T> NotFound<T>() =>
        Result.Failure<T>(Error.Failure(
            "ai_configuration.not_found",
            "The AI configuration does not exist."));
}
